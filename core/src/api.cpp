// C API implementation: validation, scene staging/commit, render control and
// readback. Every entry point catches exceptions; nothing throws across the ABI.
#include "session.h"

#include <algorithm>
#include <cmath>
#include <cstdio>
#include <cstring>
#include <initializer_list>
#include <new>
#include <string>

namespace {

// Fixed-size buffer: recording an error never allocates, so the catch paths
// below cannot throw (a second bad_alloc must not escape the C ABI).
thread_local char g_last_error[512] = "";

void set_error(const char* a, const char* b = "", const char* c = "") noexcept {
    std::snprintf(g_last_error, sizeof g_last_error, "%s%s%s", a, b, c);
}

rs_status fail(rs_status st, const std::string& msg) noexcept {
    set_error(msg.c_str());
    return st;
}
rs_status fail(rs_status st, const char* msg) noexcept {
    set_error(msg);
    return st;
}

// How many bytes of a caller's struct to read. `struct_size` versions the
// struct: a caller built against an older header passes a shorter one. Fields
// appended in the current version start at `starts`; a size that ends inside
// one of them is cut back to where that field starts, so half a field is never
// read as a value. Sizes up to the first of `starts` (older versions, checked
// by the caller) are taken as they are.
size_t whole_fields(size_t struct_size, size_t full, std::initializer_list<size_t> starts) noexcept {
    if (struct_size >= full) return full;
    if (starts.size() == 0 || struct_size <= *starts.begin()) return struct_size;
    size_t n = *starts.begin();
    for (size_t start : starts) // ascending: the last field that starts at or before the end
        if (start <= struct_size) n = start;
    return n;
}

template <class Fn>
rs_status guarded(const char* fn, Fn&& body) noexcept {
    try {
        return body();
    } catch (const std::bad_alloc&) {
        set_error(fn, ": out of memory");
        return RS_ERR_OUT_OF_MEMORY;
    } catch (const rs::DeviceError& e) {
        set_error(fn, ": ", e.what());
        return RS_ERR_DEVICE;
    } catch (const std::exception& e) {
        set_error(fn, ": ", e.what());
        return RS_ERR_INTERNAL;
    } catch (...) {
        set_error(fn, ": unknown exception");
        return RS_ERR_INTERNAL;
    }
}

#define RS_CHECK_SESSION(s) \
    if (!(s)) return fail(RS_ERR_INVALID_ARG, std::string(fn_name) + ": session is null")

template <class T>
rs_status check_struct(const T* p, const char* fn, const char* what) {
    if (!p) return fail(RS_ERR_INVALID_ARG, std::string(fn) + ": " + what + " is null");
    if (p->struct_size < sizeof(T))
        return fail(RS_ERR_INVALID_ARG, std::string(fn) + ": " + what + "->struct_size " +
                                            std::to_string(p->struct_size) + " < " + std::to_string(sizeof(T)));
    return RS_OK;
}
#define RS_CHECK_STRUCT(p, what)                                   \
    do {                                                           \
        rs_status st_ = check_struct((p), fn_name, what);         \
        if (st_ != RS_OK) return st_;                              \
    } while (0)

template <class It>
bool all_finite(It b, It e) {
    for (; b != e; ++b)
        if (!std::isfinite(*b)) return false;
    return true;
}

void copy_name(char* dst, size_t n, const std::string& src) {
    std::memset(dst, 0, n);
    std::memcpy(dst, src.data(), std::min(n - 1, src.size()));
}

bool backend_compiled(rs_backend_kind k) {
    switch (k) {
    case RS_BACKEND_AUTO:
    case RS_BACKEND_REFERENCE: return true;
#ifdef RS_WITH_CYCLES
    case RS_BACKEND_CYCLES: return true;
#endif
    default: return false;
    }
}

rs_backend_kind resolve_backend(rs_backend_kind k) {
    if (k != RS_BACKEND_AUTO) return k;
#ifdef RS_WITH_CYCLES
    return RS_BACKEND_CYCLES;
#else
    return RS_BACKEND_REFERENCE;
#endif
}

std::vector<rs_device_info> devices_for(rs_backend_kind k) {
    k = resolve_backend(k);
#ifdef RS_WITH_CYCLES
    if (k == RS_BACKEND_CYCLES) return rs::cycles_devices();
#endif
    if (k == RS_BACKEND_REFERENCE) {
        rs_device_info d{};
        d.struct_size = sizeof(rs_device_info);
        d.kind = RS_DEVICE_CPU;
        copy_name(d.name, sizeof d.name, "CPU (reference tracer)");
        copy_name(d.id, sizeof d.id, "CPU");
        d.memory_bytes = 0;
        return {d};
    }
    return {};
}

bool same(const rs::Instance& a, const rs::Instance& b) {
    return a.mesh_id == b.mesh_id && a.transform == b.transform && a.material_id == b.material_id &&
           a.layer_id == b.layer_id && a.object_index == b.object_index && a.visible == b.visible &&
           a.cast_shadows == b.cast_shadows;
}
bool same(const rs::Material& a, const rs::Material& b) { return a == b; }

// rs_material_desc as of API 0.4 ends at base_color_texture; 0.5 fields are
// read only when struct_size covers them (see core.h).
constexpr size_t kMaterialDescV04 = offsetof(rs_material_desc, specular_tint);
constexpr size_t kTextureDescV05 = sizeof(rs_texture_desc);
constexpr uint32_t kMaxTextures = 64;

#define RS_HAS_FIELD(p, T, f) (size_t((p)->struct_size) >= offsetof(T, f) + sizeof(((T*)nullptr)->f))

float clamp01(float v) { return std::clamp(v, 0.0f, 1.0f); }

// Validates and copies the API 0.5 part of a material description.
// Returns an error message, or nullptr on success.
const char* read_material_v05(const rs_material_desc* d, rs::Material& m) {
    if (!RS_HAS_FIELD(d, rs_material_desc, textures)) return nullptr;
    const float vals[] = {d->specular_tint, d->anisotropic, d->anisotropic_rotation, d->sheen, d->sheen_tint,
                          d->clearcoat, d->clearcoat_roughness, d->subsurface, d->subsurface_color[0],
                          d->subsurface_color[1], d->subsurface_color[2], d->subsurface_radius,
                          d->displacement_scale, d->displacement_midlevel};
    if (!all_finite(std::begin(vals), std::end(vals))) return "rs_material_set: non-finite value";
    m.specular_tint = clamp01(d->specular_tint);
    m.anisotropic = clamp01(d->anisotropic);
    m.anisotropic_rotation = d->anisotropic_rotation - std::floor(d->anisotropic_rotation); // wraps
    m.sheen = clamp01(d->sheen);
    m.sheen_tint = clamp01(d->sheen_tint);
    m.clearcoat = clamp01(d->clearcoat);
    m.clearcoat_roughness = clamp01(d->clearcoat_roughness);
    m.subsurface = clamp01(d->subsurface);
    for (int i = 0; i < 3; ++i) m.subsurface_color[i] = std::max(0.0f, d->subsurface_color[i]);
    m.subsurface_radius = d->subsurface_radius > 0 ? d->subsurface_radius : 0.01f;
    m.displacement_scale = d->displacement_scale;
    m.displacement_midlevel = d->displacement_midlevel;
    m.displacement_method = d->displacement_method == RS_DISPLACE_TRUE ? RS_DISPLACE_TRUE : RS_DISPLACE_BUMP;
    if (d->texture_count == 0) return nullptr;
    if (d->texture_count > kMaxTextures) return "rs_material_set: more than 64 textures";
    if (!d->textures) return "rs_material_set: textures is null";
    const uint32_t stride = d->textures[0].struct_size;
    if (stride < kTextureDescV05) return "rs_material_set: textures[0].struct_size too small";
    const auto* base = reinterpret_cast<const unsigned char*>(d->textures);
    for (uint32_t i = 0; i < d->texture_count; ++i) {
        const auto* t = reinterpret_cast<const rs_texture_desc*>(base + size_t(i) * stride);
        if (t->struct_size != stride) return "rs_material_set: textures differ in struct_size";
        if (t->slot >= RS_TEX_SLOT_COUNT || !t->path || !*t->path) continue; // newer slot or no image
        if (!std::isfinite(t->amount) || !std::isfinite(t->box_blend) ||
            !all_finite(std::begin(t->transform), std::end(t->transform)))
            return "rs_material_set: non-finite texture value";
        rs::Texture tex;
        tex.slot = t->slot;
        tex.path = t->path;
        tex.amount = std::max(0.0f, t->amount);
        tex.flags = t->flags;
        tex.projection = t->projection <= RS_TEXPROJ_WORLD_BOX ? t->projection : uint32_t(RS_TEXPROJ_UV);
        if (std::any_of(std::begin(t->transform), std::end(t->transform), [](float v) { return v != 0; }))
            std::copy(std::begin(t->transform), std::end(t->transform), tex.transform.begin());
        tex.box_blend = clamp01(t->box_blend);
        m.textures.push_back(std::move(tex));
    }
    return nullptr;
}

bool same(const rs::Camera& a, const rs::Camera& b) {
    return a.projection == b.projection && a.eye == b.eye && a.target == b.target && a.up == b.up &&
           a.fov_y_deg == b.fov_y_deg && a.ortho_height == b.ortho_height && a.lens_shift == b.lens_shift &&
           a.near_clip == b.near_clip && a.far_clip == b.far_clip;
}
bool same(const rs::Environment& a, const rs::Environment& b) {
    return a == b;
}

rs_status copy_rows(const uint8_t* src, size_t src_stride, uint8_t* dst, size_t dst_stride, uint32_t rows) {
    for (uint32_t y = 0; y < rows; ++y) std::memcpy(dst + y * dst_stride, src + y * src_stride, src_stride);
    return RS_OK;
}

} // namespace

extern "C" {

RS_API uint32_t RS_CALL rs_api_version(void) {
    return (uint32_t(RS_API_VERSION_MAJOR) << 16) | uint32_t(RS_API_VERSION_MINOR);
}

RS_API const char* RS_CALL rs_last_error(void) { return g_last_error; }

RS_API uint32_t RS_CALL rs_backend_available(rs_backend_kind backend) { return backend_compiled(backend) ? 1u : 0u; }

RS_API rs_status RS_CALL rs_device_count(rs_backend_kind backend, uint32_t* out_count) {
    const char* const fn_name = __func__; // __func__ inside the lambda would be "operator()"
    return guarded(fn_name, [&] {
        if (!out_count) return fail(RS_ERR_INVALID_ARG, "rs_device_count: out_count is null");
        if (!backend_compiled(backend)) return fail(RS_ERR_UNSUPPORTED, "rs_device_count: backend not compiled in");
        *out_count = uint32_t(devices_for(backend).size());
        return RS_OK;
    });
}

RS_API rs_status RS_CALL rs_device_get(rs_backend_kind backend, uint32_t index, rs_device_info* out) {
    const char* const fn_name = __func__; // __func__ inside the lambda would be "operator()"
    return guarded(fn_name, [&] {
        RS_CHECK_STRUCT(out, "out");
        if (!backend_compiled(backend)) return fail(RS_ERR_UNSUPPORTED, "rs_device_get: backend not compiled in");
        auto devs = devices_for(backend);
        if (index >= devs.size()) return fail(RS_ERR_NOT_FOUND, "rs_device_get: index out of range");
        const uint32_t size = out->struct_size;
        *out = devs[index];
        out->struct_size = size;
        return RS_OK;
    });
}

// ---- session ----

RS_API rs_status RS_CALL rs_session_create(const rs_session_desc* desc, rs_session** out) {
    const char* const fn_name = __func__; // __func__ inside the lambda would be "operator()"
    return guarded(fn_name, [&] {
        if (!out) return fail(RS_ERR_INVALID_ARG, "rs_session_create: out is null");
        *out = nullptr;
        RS_CHECK_STRUCT(desc, "desc");
        if (desc->backend < RS_BACKEND_AUTO || desc->backend > RS_BACKEND_CYCLES)
            return fail(RS_ERR_INVALID_ARG, "rs_session_create: unknown backend");
        if (desc->device < RS_DEVICE_AUTO || desc->device > RS_DEVICE_METAL)
            return fail(RS_ERR_INVALID_ARG, "rs_session_create: unknown device");
        if (desc->denoiser < RS_DENOISE_AUTO || desc->denoiser > RS_DENOISE_GPU)
            return fail(RS_ERR_INVALID_ARG, "rs_session_create: unknown denoiser");
        if (!backend_compiled(desc->backend))
            return fail(RS_ERR_UNSUPPORTED, "rs_session_create: backend not compiled in");

        rs::BackendCreateInfo ci;
        ci.device = desc->device;
        ci.device_id = desc->device_id ? desc->device_id : "";
        ci.denoiser = desc->denoiser;
        ci.threads = desc->threads;

        auto s = std::make_unique<rs_session>();
        std::string err;
        const rs_backend_kind kind = resolve_backend(desc->backend);
#ifdef RS_WITH_CYCLES
        if (kind == RS_BACKEND_CYCLES) {
            s->backend = rs::create_cycles_backend(ci, &err);
            if (!s->backend && desc->backend == RS_BACKEND_CYCLES)
                return fail(RS_ERR_DEVICE, "rs_session_create: Cycles backend failed: " + err);
        }
#endif
        if (!s->backend) {
            (void)kind;
            s->backend = rs::create_reference_backend(ci, &err);
        }
        if (!s->backend) return fail(RS_ERR_DEVICE, "rs_session_create: backend failed: " + err);
        s->look = rs::default_look();
        *out = s.release();
        return RS_OK;
    });
}

RS_API void RS_CALL rs_session_destroy(rs_session* s) {
    if (!s) return;
    try {
        s->stop_render();
        delete s;
    } catch (...) {
    }
}

RS_API rs_status RS_CALL rs_session_get_info(rs_session* s, rs_session_info* out) {
    const char* const fn_name = __func__; // __func__ inside the lambda would be "operator()"
    return guarded(fn_name, [&] {
        RS_CHECK_SESSION(s);
        RS_CHECK_STRUCT(out, "out");
        out->backend = s->backend->kind();
        out->device = s->backend->device();
        copy_name(out->device_name, sizeof out->device_name, s->backend->device_name());
        out->denoiser = s->backend->denoiser();
        return RS_OK;
    });
}

RS_API rs_status RS_CALL rs_set_frame_callback(rs_session* s, rs_frame_callback cb, void* user) {
    const char* const fn_name = __func__; // __func__ inside the lambda would be "operator()"
    return guarded(fn_name, [&] {
        RS_CHECK_SESSION(s);
        // Waits for an in-flight callback, so `user` may be freed after this returns.
        std::lock_guard<std::mutex> cb_lock(s->callback_mutex);
        std::lock_guard<std::mutex> lock(s->frame_mutex);
        s->callback = cb;
        s->callback_user = user;
        return RS_OK;
    });
}

// ---- staged scene ----

RS_API rs_status RS_CALL rs_scene_clear(rs_session* s) {
    const char* const fn_name = __func__; // __func__ inside the lambda would be "operator()"
    return guarded(fn_name, [&] {
        RS_CHECK_SESSION(s);
        s->meshes.clear();
        s->instances.clear();
        s->materials.clear();
        s->layers.clear();
        s->camera = rs::Camera{};
        s->environment = rs::Environment{};
        s->mark_all_dirty();
        return RS_OK;
    });
}

RS_API rs_status RS_CALL rs_mesh_set(rs_session* s, uint64_t mesh_id, const rs_mesh_desc* m) {
    const char* const fn_name = __func__; // __func__ inside the lambda would be "operator()"
    return guarded(fn_name, [&] {
        RS_CHECK_SESSION(s);
        RS_CHECK_STRUCT(m, "mesh");
        if (m->vertex_count > 0 && !m->positions) return fail(RS_ERR_INVALID_ARG, "rs_mesh_set: positions is null");
        if (m->triangle_count > 0 && !m->indices) return fail(RS_ERR_INVALID_ARG, "rs_mesh_set: indices is null");
        if (m->vertex_count > (1u << 30) || m->triangle_count > (1u << 30))
            return fail(RS_ERR_INVALID_ARG, "rs_mesh_set: mesh too large");
        auto mesh = std::make_shared<rs::Mesh>();
        const size_t nv = m->vertex_count;
        mesh->positions.assign(m->positions, m->positions + nv * 3);
        if (!all_finite(mesh->positions.begin(), mesh->positions.end()))
            return fail(RS_ERR_INVALID_ARG, "rs_mesh_set: non-finite position");
        if (m->normals && nv) {
            mesh->normals.assign(m->normals, m->normals + nv * 3);
            if (!all_finite(mesh->normals.begin(), mesh->normals.end()))
                return fail(RS_ERR_INVALID_ARG, "rs_mesh_set: non-finite normal");
        }
        if (m->uvs && nv) mesh->uvs.assign(m->uvs, m->uvs + nv * 2);
        mesh->indices.assign(m->indices, m->indices + size_t(m->triangle_count) * 3);
        for (uint32_t i : mesh->indices)
            if (i >= m->vertex_count) return fail(RS_ERR_INVALID_ARG, "rs_mesh_set: index out of range");
        s->meshes[mesh_id] = std::move(mesh);
        s->dirty_geometry = true;
        return RS_OK;
    });
}

RS_API rs_status RS_CALL rs_mesh_remove(rs_session* s, uint64_t mesh_id) {
    const char* const fn_name = __func__; // __func__ inside the lambda would be "operator()"
    return guarded(fn_name, [&] {
        RS_CHECK_SESSION(s);
        if (!s->meshes.erase(mesh_id)) return fail(RS_ERR_NOT_FOUND, "rs_mesh_remove: no such mesh");
        s->dirty_geometry = true;
        return RS_OK;
    });
}

RS_API rs_status RS_CALL rs_instance_set(rs_session* s, uint64_t instance_id, const rs_instance_desc* d) {
    const char* const fn_name = __func__; // __func__ inside the lambda would be "operator()"
    return guarded(fn_name, [&] {
        RS_CHECK_SESSION(s);
        RS_CHECK_STRUCT(d, "inst");
        if (!all_finite(std::begin(d->transform), std::end(d->transform)))
            return fail(RS_ERR_INVALID_ARG, "rs_instance_set: non-finite transform");
        rs::Instance inst;
        inst.mesh_id = d->mesh_id;
        std::copy(std::begin(d->transform), std::end(d->transform), inst.transform.begin());
        inst.material_id = d->material_id;
        inst.layer_id = d->layer_id;
        inst.object_index = d->object_index;
        inst.visible = d->visible != 0;
        inst.cast_shadows = d->cast_shadows != 0;
        auto it = s->instances.find(instance_id);
        if (it != s->instances.end() && same(it->second, inst)) return RS_OK;
        s->instances[instance_id] = inst;
        s->dirty_geometry = true;
        return RS_OK;
    });
}

RS_API rs_status RS_CALL rs_instance_remove(rs_session* s, uint64_t instance_id) {
    const char* const fn_name = __func__; // __func__ inside the lambda would be "operator()"
    return guarded(fn_name, [&] {
        RS_CHECK_SESSION(s);
        if (!s->instances.erase(instance_id)) return fail(RS_ERR_NOT_FOUND, "rs_instance_remove: no such instance");
        s->dirty_geometry = true;
        return RS_OK;
    });
}

RS_API rs_status RS_CALL rs_material_set(rs_session* s, uint32_t material_id, const rs_material_desc* d) {
    const char* const fn_name = __func__; // __func__ inside the lambda would be "operator()"
    return guarded(fn_name, [&] {
        RS_CHECK_SESSION(s);
        // API 0.4 callers pass the shorter struct (no 0.5 fields).
        if (!d) return fail(RS_ERR_INVALID_ARG, "rs_material_set: mat is null");
        if (d->struct_size < kMaterialDescV04)
            return fail(RS_ERR_INVALID_ARG, "rs_material_set: mat->struct_size " + std::to_string(d->struct_size) +
                                                " < " + std::to_string(kMaterialDescV04));
        const float vals[] = {d->base_color[0], d->base_color[1], d->base_color[2], d->metallic, d->roughness,
                              d->specular, d->transmission, d->ior, d->alpha, d->emission_color[0],
                              d->emission_color[1], d->emission_color[2], d->emission_strength};
        if (!all_finite(std::begin(vals), std::end(vals)))
            return fail(RS_ERR_INVALID_ARG, "rs_material_set: non-finite value");
        rs::Material m;
        m.base_color = {d->base_color[0], d->base_color[1], d->base_color[2]};
        m.metallic = d->metallic;
        m.roughness = d->roughness;
        m.specular = d->specular;
        m.transmission = d->transmission;
        m.ior = d->ior;
        m.alpha = d->alpha;
        m.emission_color = {d->emission_color[0], d->emission_color[1], d->emission_color[2]};
        m.emission_strength = d->emission_strength;
        m.thin_walled = d->thin_walled != 0;
        if (d->base_color_texture) m.base_color_texture = d->base_color_texture;
        if (const char* err = read_material_v05(d, m)) return fail(RS_ERR_INVALID_ARG, err);
        const bool has_base_tex = std::any_of(m.textures.begin(), m.textures.end(),
                                              [](const rs::Texture& t) { return t.slot == RS_TEX_BASE_COLOR; });
        if (!m.base_color_texture.empty() && !has_base_tex) {
            rs::Texture t;
            t.path = m.base_color_texture;
            m.textures.insert(m.textures.begin(), std::move(t));
        }
        auto it = s->materials.find(material_id);
        if (it != s->materials.end() && same(it->second, m)) return RS_OK;
        s->materials[material_id] = std::move(m);
        s->dirty_materials = true;
        return RS_OK;
    });
}

RS_API rs_status RS_CALL rs_layer_set(rs_session* s, uint32_t layer_id, const rs_layer_desc* d) {
    const char* const fn_name = __func__; // __func__ inside the lambda would be "operator()"
    return guarded(fn_name, [&] {
        RS_CHECK_SESSION(s);
        if (!d || d->struct_size < offsetof(rs_layer_desc, flags))
            return fail(RS_ERR_INVALID_ARG, "rs_layer_set: short descriptor");
        if (!all_finite(std::begin(d->color), std::end(d->color)))
            return fail(RS_ERR_INVALID_ARG, "rs_layer_set: non-finite colour");
        rs::Layer l;
        l.color = {d->color[0], d->color[1], d->color[2]};
        l.visible = d->visible != 0;
        if (RS_HAS_FIELD(d, rs_layer_desc, flags)) {
            l.glazing = (d->flags & 1u) != 0;
            l.ghost = (d->flags & 2u) != 0;
        }
        auto it = s->layers.find(layer_id);
        const bool existed = it != s->layers.end();
        const rs::Layer old = existed ? it->second : rs::Layer{};
        const bool altered = !existed || old.visible != l.visible || old.ghost != l.ghost || old.glazing != l.glazing;
        if (!altered && old.color == l.color) return RS_OK;
        s->layers[layer_id] = l;
        // Visibility changes what geometry exists; colour feeds LINE-mode fills.
        if (altered) s->dirty_geometry = true;
        if (!existed || old.color != l.color) s->dirty_materials = true;
        return RS_OK;
    });
}

RS_API rs_status RS_CALL rs_camera_set(rs_session* s, const rs_camera_desc* d) {
    const char* const fn_name = __func__; // __func__ inside the lambda would be "operator()"
    return guarded(fn_name, [&] {
        RS_CHECK_SESSION(s);
        RS_CHECK_STRUCT(d, "cam");
        if (d->projection != RS_PROJ_PERSPECTIVE && d->projection != RS_PROJ_PARALLEL)
            return fail(RS_ERR_INVALID_ARG, "rs_camera_set: unknown projection");
        const double vals[] = {d->eye[0], d->eye[1], d->eye[2], d->target[0], d->target[1], d->target[2],
                               d->up[0], d->up[1], d->up[2], d->fov_y_deg, d->ortho_height, d->lens_shift[0],
                               d->lens_shift[1], d->near_clip, d->far_clip};
        if (!all_finite(std::begin(vals), std::end(vals))) return fail(RS_ERR_INVALID_ARG, "rs_camera_set: non-finite value");
        const double f[3] = {d->target[0] - d->eye[0], d->target[1] - d->eye[1], d->target[2] - d->eye[2]};
        const double fl = std::sqrt(f[0] * f[0] + f[1] * f[1] + f[2] * f[2]);
        const double ul = std::sqrt(d->up[0] * d->up[0] + d->up[1] * d->up[1] + d->up[2] * d->up[2]);
        if (fl <= 0 || ul <= 0) return fail(RS_ERR_INVALID_ARG, "rs_camera_set: eye == target or zero up");
        const double c[3] = {f[1] * d->up[2] - f[2] * d->up[1], f[2] * d->up[0] - f[0] * d->up[2],
                             f[0] * d->up[1] - f[1] * d->up[0]};
        if (std::sqrt(c[0] * c[0] + c[1] * c[1] + c[2] * c[2]) < 1e-9 * fl * ul)
            return fail(RS_ERR_INVALID_ARG, "rs_camera_set: up is parallel to the view direction");
        if (d->projection == RS_PROJ_PERSPECTIVE && !(d->fov_y_deg > 0 && d->fov_y_deg < 179.0))
            return fail(RS_ERR_INVALID_ARG, "rs_camera_set: fov_y_deg must be in (0, 179)");
        if (d->projection == RS_PROJ_PARALLEL && !(d->ortho_height > 0))
            return fail(RS_ERR_INVALID_ARG, "rs_camera_set: ortho_height must be > 0");
        if (d->near_clip < 0 || (d->far_clip > 0 && d->far_clip <= d->near_clip))
            return fail(RS_ERR_INVALID_ARG, "rs_camera_set: bad clip range");
        rs::Camera cam;
        cam.projection = d->projection;
        for (int i = 0; i < 3; ++i) {
            cam.eye[i] = d->eye[i];
            cam.target[i] = d->target[i];
            cam.up[i] = d->up[i];
        }
        cam.fov_y_deg = d->fov_y_deg;
        cam.ortho_height = d->ortho_height;
        cam.lens_shift = {d->lens_shift[0], d->lens_shift[1]};
        cam.near_clip = d->near_clip;
        cam.far_clip = d->far_clip > 0 ? d->far_clip : 1e30;
        if (same(cam, s->camera)) return RS_OK;
        s->camera = cam;
        s->dirty_camera = true;
        return RS_OK;
    });
}

RS_API rs_status RS_CALL rs_environment_set(rs_session* s, const rs_environment_desc* d) {
    const char* const fn_name = __func__; // __func__ inside the lambda would be "operator()"
    return guarded(fn_name, [&] {
        RS_CHECK_SESSION(s);
        if (!d || d->struct_size < offsetof(rs_environment_desc, lights))
            return fail(RS_ERR_INVALID_ARG, "rs_environment_set: truncated descriptor");
        if (d->kind < RS_ENV_UNIFORM || d->kind > RS_ENV_HDRI)
            return fail(RS_ERR_INVALID_ARG, "rs_environment_set: unknown kind");
        if (d->kind == RS_ENV_HDRI && s->backend->kind() == RS_BACKEND_REFERENCE)
            return fail(RS_ERR_UNSUPPORTED, "rs_environment_set: HDRI is not supported by the reference backend");
        const double vals[] = {d->sky_color[0], d->sky_color[1], d->sky_color[2], d->strength, d->sun_direction[0],
                               d->sun_direction[1], d->sun_direction[2], d->sun_strength, d->sun_angle_deg,
                               d->hdri_rotation_deg};
        if (!all_finite(std::begin(vals), std::end(vals)))
            return fail(RS_ERR_INVALID_ARG, "rs_environment_set: non-finite value");
        rs::Environment e;
        e.kind = d->kind;
        e.sky_color = {d->sky_color[0], d->sky_color[1], d->sky_color[2]};
        e.strength = d->strength;
        const double sl = std::sqrt(d->sun_direction[0] * d->sun_direction[0] + d->sun_direction[1] * d->sun_direction[1] +
                                    d->sun_direction[2] * d->sun_direction[2]);
        if (d->kind == RS_ENV_SUN_SKY && !(sl > 0))
            return fail(RS_ERR_INVALID_ARG, "rs_environment_set: sun_direction is zero");
        if (sl > 0)
            e.sun_direction = {d->sun_direction[0] / sl, d->sun_direction[1] / sl, d->sun_direction[2] / sl};
        e.sun_strength = d->sun_strength;
        e.sun_angle_deg = d->sun_angle_deg;
        if (d->hdri_path) e.hdri_path = d->hdri_path;
        e.hdri_rotation_deg = d->hdri_rotation_deg;
        e.ground_shadow_catcher = d->ground_shadow_catcher != 0;
        if (d->struct_size >= sizeof(*d)) {
            if (d->ground_mode > 2 || !std::isfinite(d->ground_elevation) || d->light_count > 4096 ||
                (d->light_count && !d->lights))
                return fail(RS_ERR_INVALID_ARG, "rs_environment_set: invalid ground or light array");
            e.ground_mode = d->ground_mode;
            e.ground_elevation = d->ground_elevation;
            e.lights.reserve(d->light_count);
            for (uint32_t i = 0; i < d->light_count; ++i) {
                const auto& l = d->lights[i];
                if (l.kind > 4 || !std::isfinite(l.power) || l.power < 0 || !(l.smooth >= 0 && l.smooth <= 1) ||
                    !(l.spot_angle >= 0 && l.spot_angle <= 3.142f))
                    return fail(RS_ERR_INVALID_ARG, "rs_environment_set: invalid lamp");
                rs::Lamp lamp;
                lamp.kind = l.kind;
                for (int j = 0; j < 3; ++j) {
                    if (!(l.color[j] >= 0 && l.color[j] <= 1) || !(std::abs(l.location[j]) < 1e15) ||
                        !(std::abs(l.direction[j]) < 1e15) || !(std::abs(l.u[j]) < 1e15) || !(std::abs(l.v[j]) < 1e15))
                        return fail(RS_ERR_INVALID_ARG, "rs_environment_set: invalid lamp vector");
                    lamp.location[j] = l.location[j]; lamp.color[j] = l.color[j];
                    lamp.direction[j] = l.direction[j]; lamp.u[j] = l.u[j]; lamp.v[j] = l.v[j];
                }
                lamp.power = l.power; lamp.angle = l.spot_angle; lamp.smooth = l.smooth;
                lamp.shadows = l.cast_shadows != 0;
                e.lights.push_back(lamp);
            }
        }
        if (same(e, s->environment)) return RS_OK;
        s->environment = std::move(e);
        s->dirty_environment = true;
        return RS_OK;
    });
}

RS_API rs_status RS_CALL rs_scene_commit(rs_session* s, uint64_t revision) {
    const char* const fn_name = __func__; // __func__ inside the lambda would be "operator()"
    return guarded(fn_name, [&] {
        RS_CHECK_SESSION(s);
        if (s->dirty_geometry || s->dirty_full_reset || !s->committed) {
            for (const auto& [id, inst] : s->instances)
                if (!s->meshes.count(inst.mesh_id))
                    return fail(RS_ERR_NOT_FOUND, "rs_scene_commit: instance " + std::to_string(id) +
                                                      " references unknown mesh " + std::to_string(inst.mesh_id) +
                                                      "; nothing committed");
        }
        const auto now = rs_session::clock::now();
        const bool changed = s->any_dirty() || !s->committed;
        s->committed = s->make_snapshot(revision);
        s->commit_time = now;
        if (s->committed->full_reset) {
            // A replacement snapshot can reuse a revision. Drain old callbacks
            // before a look change can republish pixels from the previous scene.
            if (s->render_active) s->stop_render();
            std::lock_guard<std::mutex> lock(s->frame_mutex);
            s->have_frame = false;
            s->display_valid = false;
            s->line_scene.reset();
        }
        if (!s->render_active) {
            s->backend->set_scene(s->committed);
            return RS_OK;
        }
        if (changed) {
            s->restart_render(now);
        } else {
            // Nothing changed: keep accumulating; later frames carry the new revision.
            s->backend->set_scene(s->committed);
            s->render_revision.store(revision);
        }
        return RS_OK;
    });
}

// ---- rendering ----

RS_API rs_status RS_CALL rs_render_start(rs_session* s, const rs_render_settings* d) {
    const char* const fn_name = __func__; // __func__ inside the lambda would be "operator()"
    return guarded(fn_name, [&] {
        RS_CHECK_SESSION(s);
        // API 0.2/0.3 callers have no trailing flags word.
        if (!d || d->struct_size < offsetof(rs_render_settings, flags))
            return fail(RS_ERR_INVALID_ARG, "rs_render_start: missing or truncated settings");
        // API 0.4..0.6 callers stop after flags (32 bytes); 0.7 appended the rest.
        const uint32_t flags = d->struct_size >= offsetof(rs_render_settings, surface) ? d->flags : 0;
        if (flags & ~uint32_t(RS_RENDER_TRANSPARENT | RS_RENDER_NO_SHADOWS | RS_RENDER_NO_LAMPS |
                              RS_RENDER_NO_PORTALS | RS_RENDER_GROUND | RS_RENDER_PREVIEW |
                              RS_RENDER_MOTION | RS_RENDER_SOFT_EDGES | RS_RENDER_AO_OVERLAY))
            return fail(RS_ERR_INVALID_ARG, "rs_render_start: unsupported flags");
        if (d->width == 0 || d->height == 0 || d->width > 16384 || d->height > 16384)
            return fail(RS_ERR_INVALID_ARG, "rs_render_start: width/height must be 1..16384");
        if (d->mode < RS_MODE_PHOTO || d->mode > RS_MODE_RESIN || d->mode == 3)
            return fail(RS_ERR_INVALID_ARG, "rs_render_start: unknown mode");
        // Trailing 0.7 fields: zero (the defaults) for callers whose struct ends earlier.
        rs_render_settings v{};
        std::memcpy(&v, d,
                    whole_fields(d->struct_size, sizeof(rs_render_settings),
                                 {offsetof(rs_render_settings, surface), offsetof(rs_render_settings, clay_color),
                                  offsetof(rs_render_settings, ao_strength), offsetof(rs_render_settings, toon_bands),
                                  offsetof(rs_render_settings, toon_light), offsetof(rs_render_settings, edge_radius),
                                  offsetof(rs_render_settings, color_amount), offsetof(rs_render_settings, resin_opacity)}));
        if (v.surface > RS_SURFACE_LAYER) return fail(RS_ERR_INVALID_ARG, "rs_render_start: unknown surface");
        if (v.toon_light > RS_TOON_LIGHT_CAMERA)
            return fail(RS_ERR_INVALID_ARG, "rs_render_start: unknown toon_light");
        for (float c : v.clay_color)
            if (!std::isfinite(c) || c < 0 || c > 1)
                return fail(RS_ERR_INVALID_ARG, "rs_render_start: clay_color must be in [0, 1]");
        if (!std::isfinite(v.ao_strength) || (v.ao_strength != 0 && (v.ao_strength < 0.25f || v.ao_strength > 4)))
            return fail(RS_ERR_INVALID_ARG, "rs_render_start: ao_strength must be in [0.25, 4] (0 = default)");
        if (v.toon_bands != 0 && (v.toon_bands < 2 || v.toon_bands > 5))
            return fail(RS_ERR_INVALID_ARG, "rs_render_start: toon_bands must be 2..5 (0 = default)");
        if (!std::isfinite(v.edge_radius) || v.edge_radius < 0 || v.edge_radius > 0.1f)
            return fail(RS_ERR_INVALID_ARG, "rs_render_start: edge_radius must be in [0, 0.1] (0 = default)");
        if (!std::isfinite(v.color_amount) || v.color_amount < 0 || v.color_amount > 1)
            return fail(RS_ERR_INVALID_ARG, "rs_render_start: color_amount must be in [0, 1] (0 = default)");
        if (!std::isfinite(v.resin_opacity) || v.resin_opacity < 0 || v.resin_opacity > 1)
            return fail(RS_ERR_INVALID_ARG, "rs_render_start: resin_opacity must be in [0, 1] (0 = default)");
        if (!std::isfinite(d->preview_scale) || d->preview_scale < 0 || d->preview_scale > 1)
            return fail(RS_ERR_INVALID_ARG, "rs_render_start: preview_scale must be in [0, 1] (0 = full)");
        if (!std::isfinite(d->ao_distance) || d->ao_distance < 0)
            return fail(RS_ERR_INVALID_ARG, "rs_render_start: ao_distance must be >= 0 (0 = default)");
        s->stop_render();
        s->settings.width = d->width;
        s->settings.height = d->height;
        s->settings.mode = d->mode;
        s->settings.max_samples = d->max_samples;
        s->settings.preview_scale = d->preview_scale > 0 ? d->preview_scale : 1.0f;
        s->settings.ao_distance = d->ao_distance > 0 ? d->ao_distance : 1.0f;
        s->settings.transparent = (flags & RS_RENDER_TRANSPARENT) != 0;
        s->settings.shadows = (flags & RS_RENDER_NO_SHADOWS) == 0;
        s->settings.lamps = !(flags & RS_RENDER_NO_LAMPS);
        s->settings.portals = !(flags & RS_RENDER_NO_PORTALS);
        s->settings.ground = (flags & RS_RENDER_GROUND) != 0;
        s->settings.preview = (flags & RS_RENDER_PREVIEW) != 0;
        s->settings.motion = (flags & RS_RENDER_MOTION) != 0;
        s->settings.surface = rs_surface(v.surface);
        s->settings.clay_color = {v.clay_color[0], v.clay_color[1], v.clay_color[2]};
        s->settings.ao_strength = v.ao_strength > 0 ? v.ao_strength : 1.0f;
        s->settings.toon_bands = v.toon_bands ? v.toon_bands : 3;
        s->settings.toon_light = rs_toon_light(v.toon_light);
        s->settings.soft_edges = (flags & RS_RENDER_SOFT_EDGES) != 0;
        s->settings.edge_radius = v.edge_radius > 0 ? v.edge_radius : 0.004f;
        s->settings.color_amount = v.color_amount > 0 ? v.color_amount : 1.0f;
        s->settings.resin_opacity = v.resin_opacity > 0 ? v.resin_opacity : rs::kDefaultResinOpacity;
        s->settings.ao_overlay = (flags & RS_RENDER_AO_OVERLAY) != 0;
        s->render_active = true;
        try {
            s->restart_render(rs_session::clock::now());
        } catch (...) {
            s->render_active = false; // e.g. rs::DeviceError: no device could render
            throw;
        }
        return RS_OK;
    });
}

RS_API rs_status RS_CALL rs_render_cancel(rs_session* s) {
    const char* const fn_name = __func__; // __func__ inside the lambda would be "operator()"
    return guarded(fn_name, [&] {
        RS_CHECK_SESSION(s);
        s->render_active = false;
        s->stop_render();
        return RS_OK;
    });
}

RS_API rs_status RS_CALL rs_render_get_status(rs_session* s, rs_render_status* out) {
    const char* const fn_name = __func__; // __func__ inside the lambda would be "operator()"
    return guarded(fn_name, [&] {
        RS_CHECK_SESSION(s);
        RS_CHECK_STRUCT(out, "out");
        const std::string err = s->backend->render_error();
        out->failed = err.empty() ? 0 : 1;
        copy_name(out->message, sizeof out->message, err);
        return RS_OK;
    });
}

RS_API rs_status RS_CALL rs_look_set(rs_session* s, const rs_look_desc* d) {
    const char* const fn_name = __func__; // __func__ inside the lambda would be "operator()"
    const rs_status st = guarded(fn_name, [&]() -> rs_status {
        RS_CHECK_SESSION(s);
        // API 0.4 callers pass the struct without haze/glare: those stay 0.
        if (!d || d->struct_size < offsetof(rs_look_desc, haze))
            return fail(RS_ERR_INVALID_ARG, "rs_look_set: look is null or its struct_size is too small");
        rs_look_desc l{};
        std::memcpy(&l, d,
                    whole_fields(d->struct_size, sizeof(rs_look_desc),
                                 {offsetof(rs_look_desc, outline), offsetof(rs_look_desc, backdrop),
                                  offsetof(rs_look_desc, backdrop_color), offsetof(rs_look_desc, backdrop_color2)}));
        if (l.view != RS_VIEW_AGX && l.view != RS_VIEW_STANDARD)
            return fail(RS_ERR_INVALID_ARG, "rs_look_set: unknown view transform");
        const float vals[] = {l.exposure_ev, l.white_balance_k, l.contrast, l.saturation, l.grain, l.vignette,
                              l.haze, l.haze_distance, l.haze_color[0], l.haze_color[1], l.haze_color[2], l.glare, l.line_weight,
                              l.outline, l.backdrop_color[0], l.backdrop_color[1], l.backdrop_color[2],
                              l.backdrop_color2[0], l.backdrop_color2[1], l.backdrop_color2[2]};
        if (!all_finite(std::begin(vals), std::end(vals))) return fail(RS_ERR_INVALID_ARG, "rs_look_set: non-finite value");
        if (l.backdrop > RS_BACKDROP_GRADIENT) return fail(RS_ERR_INVALID_ARG, "rs_look_set: unknown backdrop");
        for (int i = 0; i < 3; ++i)
            if (l.backdrop_color[i] < 0 || l.backdrop_color2[i] < 0)
                return fail(RS_ERR_INVALID_ARG, "rs_look_set: backdrop colours must be >= 0");
        if (l.line_weight == 0) l.line_weight = 1;
        if (l.line_weight < 0.25f || l.line_weight > 4)
            return fail(RS_ERR_INVALID_ARG, "rs_look_set: line weight must be in [0.25, 4]");
        if (l.white_balance_k < 1000 || l.white_balance_k > 40000)
            return fail(RS_ERR_INVALID_ARG, "rs_look_set: white_balance_k must be in [1000, 40000]");
        if (!(l.contrast > 0) || l.saturation < 0)
            return fail(RS_ERR_INVALID_ARG, "rs_look_set: contrast must be > 0 and saturation >= 0");
        if (l.haze_distance < 0 || l.haze_color[0] < 0 || l.haze_color[1] < 0 || l.haze_color[2] < 0)
            return fail(RS_ERR_INVALID_ARG, "rs_look_set: haze_distance and haze_color must be >= 0");
        std::lock_guard<std::mutex> lock(s->frame_mutex);
        s->look = l;
        s->look.struct_size = sizeof(rs_look_desc);
        s->look.exposure_ev = std::clamp(l.exposure_ev, -32.0f, 32.0f);
        s->look.grain = std::clamp(l.grain, 0.0f, 1.0f);
        s->look.vignette = std::clamp(l.vignette, 0.0f, 1.0f);
        s->look.haze = std::clamp(l.haze, 0.0f, 1.0f);
        s->look.glare = std::clamp(l.glare, 0.0f, 1.0f);
        s->look.outline = std::clamp(l.outline, -1.0f, 1.0f);
        s->display_valid = false;
        return RS_OK;
    });
    if (st != RS_OK || !s) return st;
    // Re-apply the look to the last frame now, then tell the app (same frame info).
    return guarded(fn_name, [&] {
        std::lock_guard<std::mutex> cb_lock(s->callback_mutex); // same order as on_frame
        rs_frame_callback cb;
        void* user;
        rs_frame_info info;
        {
            std::lock_guard<std::mutex> lock(s->frame_mutex);
            if (!s->have_frame) return RS_OK;
            s->ensure_display_locked();
            cb = s->callback;
            user = s->callback_user;
            info = s->frame_info;
        }
        if (cb) cb(user, &info);
        return RS_OK;
    });
}

// ---- readback ----
// One implementation for all read functions. cap_w/cap_h == 0 means the legacy
// "caller guarantees the size" functions; otherwise the destination capacity is
// checked against the frame under the frame lock.

namespace {
enum class ReadKind { Display, Linear, Pass };

rs_status read_frame(const char* fn_name, rs_session* s, ReadKind kind, rs_pass pass, void* dst, size_t stride,
                     uint32_t cap_w, uint32_t cap_h, bool checked, uint32_t* out_channels, rs_frame_info* out_info) {
    RS_CHECK_SESSION(s);
    if (out_info) RS_CHECK_STRUCT(out_info, "out_info");
    std::lock_guard<std::mutex> lock(s->frame_mutex);
    if (!s->have_frame) return fail(RS_ERR_NOT_FOUND, std::string(fn_name) + ": no frame yet");
    const uint32_t w = s->frame.width, h = s->frame.height;
    const std::vector<float>* buf = nullptr;
    uint32_t ch = 4;
    size_t bpp = 16;
    switch (kind) {
    case ReadKind::Display: bpp = 4; break;
    case ReadKind::Linear: buf = &s->frame.color; break;
    case ReadKind::Pass:
        switch (pass) {
        case RS_PASS_DEPTH: buf = &s->frame.depth, ch = 1; break;
        case RS_PASS_NORMAL: buf = &s->frame.normal; break;
        case RS_PASS_ALBEDO: buf = &s->frame.albedo; break;
        case RS_PASS_AO: buf = &s->frame.ao, ch = 1; break;
        case RS_PASS_OBJECT_ID: buf = &s->frame.object_id, ch = 1; break;
        default: return fail(RS_ERR_INVALID_ARG, std::string(fn_name) + ": unknown pass");
        }
        bpp = size_t(ch) * sizeof(float);
        break;
    }
    if (buf && buf->size() < size_t(w) * h * ch)
        return fail(kind == ReadKind::Pass ? RS_ERR_NOT_FOUND : RS_ERR_INTERNAL,
                    std::string(fn_name) + ": buffer not produced by this backend");
    if (out_channels) *out_channels = ch;
    if (out_info) {
        const uint32_t size = out_info->struct_size;
        *out_info = s->frame_info;
        out_info->struct_size = size;
    }
    if (!dst) return RS_OK; // size query
    const size_t row = size_t(w) * bpp;
    if (checked) {
        if (size_t(cap_w) * bpp > stride)
            return fail(RS_ERR_INVALID_ARG, std::string(fn_name) + ": stride < capacity_width * bytes per pixel");
        if (w > cap_w || h > cap_h)
            return fail(RS_ERR_FRAME_SIZE, std::string(fn_name) + ": frame " + std::to_string(w) + "x" +
                                               std::to_string(h) + " does not fit the destination " +
                                               std::to_string(cap_w) + "x" + std::to_string(cap_h));
    }
    if (stride < row) return fail(RS_ERR_INVALID_ARG, std::string(fn_name) + ": stride < width * bytes per pixel");
    const uint8_t* src;
    if (kind == ReadKind::Display) {
        s->ensure_display_locked();
        src = s->display.data();
    } else {
        src = reinterpret_cast<const uint8_t*>(buf->data());
    }
    copy_rows(src, row, static_cast<uint8_t*>(dst), stride, h);
    return RS_OK;
}
} // namespace

#define RS_READ(kind, pass, dst, stride, cw, ch_, checked, outc, info)                                          \
    const char* const fn_name = __func__;                                                                     \
    return guarded(fn_name, [&] { return read_frame(fn_name, s, kind, pass, dst, stride, cw, ch_, checked, outc, info); })

RS_API rs_status RS_CALL rs_frame_read_display(rs_session* s, uint8_t* rgba8, size_t stride, rs_frame_info* out_info) {
    RS_READ(ReadKind::Display, RS_PASS_DEPTH, rgba8, stride, 0, 0, false, nullptr, out_info);
}

RS_API rs_status RS_CALL rs_frame_read_linear(rs_session* s, float* rgba32f, size_t stride, rs_frame_info* out_info) {
    RS_READ(ReadKind::Linear, RS_PASS_DEPTH, rgba32f, stride, 0, 0, false, nullptr, out_info);
}

RS_API rs_status RS_CALL rs_frame_read_pass(rs_session* s, rs_pass pass, float* dst, size_t stride, uint32_t* out_channels) {
    RS_READ(ReadKind::Pass, pass, dst, stride, 0, 0, false, out_channels, nullptr);
}

RS_API rs_status RS_CALL rs_frame_read_display_into(rs_session* s, uint8_t* rgba8, size_t stride, uint32_t capacity_width,
                                                    uint32_t capacity_height, rs_frame_info* out_info) {
    RS_READ(ReadKind::Display, RS_PASS_DEPTH, rgba8, stride, capacity_width, capacity_height, true, nullptr, out_info);
}

RS_API rs_status RS_CALL rs_frame_read_linear_into(rs_session* s, float* rgba32f, size_t stride, uint32_t capacity_width,
                                                   uint32_t capacity_height, rs_frame_info* out_info) {
    RS_READ(ReadKind::Linear, RS_PASS_DEPTH, rgba32f, stride, capacity_width, capacity_height, true, nullptr, out_info);
}

RS_API rs_status RS_CALL rs_frame_read_pass_into(rs_session* s, rs_pass pass, float* dst, size_t stride,
                                                 uint32_t capacity_width, uint32_t capacity_height,
                                                 uint32_t* out_channels, rs_frame_info* out_info) {
    RS_READ(ReadKind::Pass, pass, dst, stride, capacity_width, capacity_height, true, out_channels, out_info);
}

} // extern "C"
