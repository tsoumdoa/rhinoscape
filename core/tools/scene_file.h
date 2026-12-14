// Header-only reader for `.rsscene` scene files (docs/scene-file.md, version 1),
// plus a small writer used by the tests to produce files for the reader.
//
//   rs_scene::Scene scene;
//   std::string err;
//   if (!rs_scene::load(path, scene, err)) ...           // parse the whole file
//   if (!rs_scene::stage(session, scene, err)) ...       // rs_mesh_set, rs_instance_set, ...
//   rs_scene::Counts c = rs_scene::count(scene);
//
// or in one call: rs_scene::read_scene(session, path, &counts, err). Staging
// does not clear the session and does not commit: call rs_scene_commit after.
#pragma once

#include <rhinoscape/core.h>

#include <algorithm>
#include <array>
#include <cmath>
#include <cstdint>
#include <cstring>
#include <filesystem>
#include <fstream>
#include <string>
#include <vector>

namespace rs_scene {

constexpr uint32_t kVersion = 1;
constexpr char kMagic[8] = {'R', 'S', 'S', 'C', 'E', 'N', 'E', '\0'};

struct Camera {
    rs_camera_desc desc{};      // struct_size set by the reader
    double frustum_aspect = 0;  // width / height of the source viewport, 0 = unknown
};

struct Environment {
    rs_environment_desc desc{}; // hdri_path and lights point into the members below
    std::string hdri_path;
    std::vector<rs_light_desc> lights;

    // The descriptor with its pointers set to this object's members.
    rs_environment_desc api_desc() const {
        rs_environment_desc d = desc;
        d.struct_size = sizeof d;
        d.hdri_path = hdri_path.c_str();
        d.lights = lights.empty() ? nullptr : lights.data();
        d.light_count = uint32_t(lights.size());
        return d;
    }
};

struct Layer {
    uint32_t id = 0;
    rs_layer_desc desc{};
    std::string full_path;      // informational, not part of the C API
};

struct Texture {
    uint32_t slot = 0;
    std::string path;
    float amount = 1;
    uint32_t flags = 0;
    uint32_t projection = 0;
    float transform[12] = {};
    float box_blend = 0;
};

struct Material {
    uint32_t id = 0;
    std::string name;           // informational, not part of the C API
    rs_material_desc desc{};    // texture pointers are filled in by stage()
    std::vector<Texture> textures;
};

struct Mesh {
    uint64_t id = 0;
    std::vector<float> positions, normals, uvs; // normals / uvs empty if absent
    std::vector<uint32_t> indices;
};

struct Instance {
    uint64_t id = 0;
    rs_instance_desc desc{};
};

struct Scene {
    bool has_camera = false;
    Camera camera;
    bool has_environment = false;
    Environment environment;
    std::vector<Layer> layers;
    std::vector<Material> materials;
    std::vector<Mesh> meshes;
    std::vector<Instance> instances;
};

struct Counts {
    uint32_t meshes = 0, instances = 0, materials = 0, layers = 0, lights = 0, textures = 0;
    uint64_t triangles = 0;           // unique, summed over the meshes
    uint64_t instanced_triangles = 0; // summed over the instances whose mesh exists
};

inline Counts count(const Scene& s) {
    Counts c;
    c.meshes = uint32_t(s.meshes.size());
    c.instances = uint32_t(s.instances.size());
    c.materials = uint32_t(s.materials.size());
    c.layers = uint32_t(s.layers.size());
    c.lights = s.has_environment ? uint32_t(s.environment.lights.size()) : 0;
    std::vector<std::pair<uint64_t, uint64_t>> tris; // mesh id -> triangles
    tris.reserve(s.meshes.size());
    for (const auto& m : s.meshes) {
        c.triangles += m.indices.size() / 3;
        tris.emplace_back(m.id, m.indices.size() / 3);
    }
    std::sort(tris.begin(), tris.end());
    for (const auto& i : s.instances) {
        auto it = std::lower_bound(tris.begin(), tris.end(), std::make_pair(i.desc.mesh_id, uint64_t(0)));
        if (it != tris.end() && it->first == i.desc.mesh_id) c.instanced_triangles += it->second;
    }
    for (const auto& m : s.materials) c.textures += uint32_t(m.textures.size());
    return c;
}

// World-space bounds of the visible instances. Returns false if there are none.
inline bool bounds(const Scene& s, double lo[3], double hi[3]) {
    struct Box { uint64_t id; float lo[3], hi[3]; };
    std::vector<Box> boxes;
    for (const auto& m : s.meshes) {
        if (m.positions.size() < 3) continue;
        Box b{m.id, {INFINITY, INFINITY, INFINITY}, {-INFINITY, -INFINITY, -INFINITY}};
        for (size_t v = 0; v + 2 < m.positions.size(); v += 3)
            for (int k = 0; k < 3; ++k)
                b.lo[k] = std::min(b.lo[k], m.positions[v + k]), b.hi[k] = std::max(b.hi[k], m.positions[v + k]);
        boxes.push_back(b);
    }
    std::sort(boxes.begin(), boxes.end(), [](const Box& a, const Box& b) { return a.id < b.id; });
    bool any = false;
    for (int k = 0; k < 3; ++k) lo[k] = INFINITY, hi[k] = -INFINITY;
    for (const auto& i : s.instances) {
        if (!i.desc.visible) continue;
        auto it = std::lower_bound(boxes.begin(), boxes.end(), i.desc.mesh_id,
                                   [](const Box& b, uint64_t id) { return b.id < id; });
        if (it == boxes.end() || it->id != i.desc.mesh_id) continue;
        const double* t = i.desc.transform;
        for (int c = 0; c < 8; ++c) {
            const double p[3] = {(c & 1) ? it->hi[0] : it->lo[0], (c & 2) ? it->hi[1] : it->lo[1],
                                 (c & 4) ? it->hi[2] : it->lo[2]};
            for (int k = 0; k < 3; ++k) {
                const double w = t[k * 4] * p[0] + t[k * 4 + 1] * p[1] + t[k * 4 + 2] * p[2] + t[k * 4 + 3];
                lo[k] = std::min(lo[k], w), hi[k] = std::max(hi[k], w);
            }
        }
        any = true;
    }
    return any;
}

namespace detail {

inline std::string utf8(const std::filesystem::path& p) {
    const auto u = p.u8string();
    return std::string(u.begin(), u.end());
}

inline bool host_little_endian() {
    const uint16_t one = 1;
    uint8_t b;
    std::memcpy(&b, &one, 1);
    return b == 1;
}

// Sequential reader over a file of known size; every read is bounds-checked so
// a truncated file is reported instead of read past its end.
class Reader {
public:
    explicit Reader(const std::filesystem::path& p) : f_(p, std::ios::binary) {
        std::error_code ec;
        const auto n = std::filesystem::file_size(p, ec);
        remaining_ = ec ? 0 : uint64_t(n);
    }
    bool is_open() const { return bool(f_); }
    uint64_t remaining() const { return remaining_; }
    std::string where = "header"; // section / record, for error messages

    bool raw(void* dst, uint64_t n) {
        if (n > remaining_) return false;
        if (n == 0) return true;
        f_.read(static_cast<char*>(dst), std::streamsize(n));
        if (uint64_t(f_.gcount()) != n) return false;
        remaining_ -= n;
        return true;
    }
    template <class T> bool get(T& v) { return raw(&v, sizeof v); }
    template <class T> bool get(T* v, size_t n) { return raw(v, uint64_t(sizeof(T)) * n); }
    // Reads n elements into a vector after checking they fit in the rest of the file.
    template <class T> bool array(std::vector<T>& v, uint64_t n) {
        if (n > remaining_ / sizeof(T)) return false;
        v.resize(size_t(n));
        return get(v.data(), size_t(n));
    }
    bool str(std::string& s) {
        uint32_t n = 0;
        if (!get(n) || n > remaining_) return false;
        s.resize(n);
        return raw(s.data(), n);
    }
    // A u32 count whose records need at least min_record_bytes each.
    bool count(uint32_t& n, uint64_t min_record_bytes) {
        return get(n) && uint64_t(n) * min_record_bytes <= remaining_;
    }

private:
    std::ifstream f_;
    uint64_t remaining_ = 0;
};

class Writer {
public:
    explicit Writer(const std::filesystem::path& p) : f_(p, std::ios::binary | std::ios::trunc) {}
    bool ok() const { return bool(f_); }
    bool close() { f_.close(); return !f_.fail(); }
    void raw(const void* p, size_t n) { if (n) f_.write(static_cast<const char*>(p), std::streamsize(n)); }
    template <class T> void put(const T& v) { raw(&v, sizeof v); }
    template <class T> void put(const T* v, size_t n) { raw(v, sizeof(T) * n); }
    void str(const std::string& s) { put(uint32_t(s.size())); raw(s.data(), s.size()); }

private:
    std::ofstream f_;
};

} // namespace detail

// Parses a whole file into `out`. Returns false with a message in `err` for a
// missing file, a wrong magic, version or flags, a file that ends early or one
// with bytes left over after the last section.
inline bool load(const std::filesystem::path& path, Scene& out, std::string& err) {
    out = Scene{};
    if (!detail::host_little_endian()) {
        err = "scene file: big-endian hosts are not supported";
        return false;
    }
    detail::Reader r(path);
    if (!r.is_open()) {
        err = "scene file: cannot open " + detail::utf8(path);
        return false;
    }
    const std::string name = detail::utf8(path.filename());
    auto truncated = [&]() {
        err = "scene file " + name + ": truncated (file ends early in " + r.where + ")";
        return false;
    };

    char magic[8];
    if (!r.get(magic, 8)) {
        err = "scene file " + name + ": not an .rsscene file (too short)";
        return false;
    }
    if (std::memcmp(magic, kMagic, 8) != 0) {
        err = "scene file " + name + ": not an .rsscene file (wrong magic)";
        return false;
    }
    uint32_t version = 0, flags = 0;
    if (!r.get(version)) return truncated();
    if (version != kVersion) {
        err = "scene file " + name + ": unsupported version " + std::to_string(version) + " (this reader reads " +
              std::to_string(kVersion) + ")";
        return false;
    }
    if (!r.get(flags)) return truncated();
    if (flags != 0) {
        err = "scene file " + name + ": unsupported header flags " + std::to_string(flags) + " (must be 0)";
        return false;
    }

    // Camera
    r.where = "camera";
    uint32_t present = 0;
    if (!r.get(present)) return truncated();
    if (present) {
        auto& c = out.camera.desc;
        c.struct_size = sizeof c;
        int32_t proj = 0;
        if (!r.get(proj) || !r.get(c.eye, 3) || !r.get(c.target, 3) || !r.get(c.up, 3) || !r.get(c.fov_y_deg) ||
            !r.get(c.ortho_height) || !r.get(c.lens_shift, 2) || !r.get(c.near_clip) || !r.get(c.far_clip) ||
            !r.get(out.camera.frustum_aspect))
            return truncated();
        c.projection = rs_projection(proj);
        out.has_camera = true;
    }

    // Environment
    r.where = "environment";
    if (!r.get(present)) return truncated();
    if (present) {
        auto& e = out.environment;
        auto& d = e.desc;
        d.struct_size = sizeof d;
        int32_t kind = 0;
        uint32_t catcher = 0, light_count = 0;
        if (!r.get(kind) || !r.get(d.sky_color, 3) || !r.get(d.strength) || !r.get(d.sun_direction, 3) ||
            !r.get(d.sun_strength) || !r.get(d.sun_angle_deg) || !r.str(e.hdri_path) || !r.get(d.hdri_rotation_deg) ||
            !r.get(catcher) || !r.get(d.ground_mode) || !r.get(d.ground_elevation))
            return truncated();
        d.kind = rs_env_kind(kind);
        d.ground_shadow_catcher = int32_t(catcher);
        constexpr uint64_t kLightBytes = 4 + 12 + 4 * 24 + 12 + 4;
        if (!r.count(light_count, kLightBytes)) return truncated();
        e.lights.resize(light_count);
        for (uint32_t i = 0; i < light_count; ++i) {
            r.where = "environment light " + std::to_string(i);
            auto& l = e.lights[i];
            uint32_t cast = 0;
            if (!r.get(l.kind) || !r.get(l.color, 3) || !r.get(l.location, 3) || !r.get(l.direction, 3) ||
                !r.get(l.u, 3) || !r.get(l.v, 3) || !r.get(l.power) || !r.get(l.spot_angle) || !r.get(l.smooth) ||
                !r.get(cast))
                return truncated();
            l.cast_shadows = int32_t(cast);
        }
        out.has_environment = true;
    }

    // Layers
    r.where = "layers";
    uint32_t n = 0;
    if (!r.count(n, 4 + 12 + 4 + 4 + 4)) return truncated();
    out.layers.resize(n);
    for (uint32_t i = 0; i < n; ++i) {
        r.where = "layer " + std::to_string(i);
        auto& l = out.layers[i];
        l.desc.struct_size = sizeof l.desc;
        uint32_t visible = 0;
        if (!r.get(l.id) || !r.get(l.desc.color, 3) || !r.get(visible) || !r.get(l.desc.flags) || !r.str(l.full_path))
            return truncated();
        l.desc.visible = int32_t(visible);
    }

    // Materials
    r.where = "materials";
    constexpr uint64_t kMaterialBytes = 4 + 4 + 27 * 4 + 3 * 4; // id, name length, 27 f32, 3 u32
    if (!r.count(n, kMaterialBytes)) return truncated();
    out.materials.resize(n);
    for (uint32_t i = 0; i < n; ++i) {
        r.where = "material " + std::to_string(i);
        auto& m = out.materials[i];
        auto& d = m.desc;
        d.struct_size = sizeof d;
        uint32_t thin = 0, tex_count = 0;
        if (!r.get(m.id) || !r.str(m.name) || !r.get(d.base_color, 3) || !r.get(d.metallic) || !r.get(d.roughness) ||
            !r.get(d.specular) || !r.get(d.transmission) || !r.get(d.ior) || !r.get(d.alpha) ||
            !r.get(d.emission_color, 3) || !r.get(d.emission_strength) || !r.get(thin) || !r.get(d.specular_tint) ||
            !r.get(d.anisotropic) || !r.get(d.anisotropic_rotation) || !r.get(d.sheen) || !r.get(d.sheen_tint) ||
            !r.get(d.clearcoat) || !r.get(d.clearcoat_roughness) || !r.get(d.subsurface) ||
            !r.get(d.subsurface_color, 3) || !r.get(d.subsurface_radius) || !r.get(d.displacement_scale) ||
            !r.get(d.displacement_midlevel) || !r.get(d.displacement_method))
            return truncated();
        d.thin_walled = int32_t(thin);
        constexpr uint64_t kTextureBytes = 4 + 4 + 4 + 4 + 4 + 48 + 4;
        if (!r.count(tex_count, kTextureBytes)) return truncated();
        m.textures.resize(tex_count);
        for (uint32_t t = 0; t < tex_count; ++t) {
            r.where = "material " + std::to_string(i) + " texture " + std::to_string(t);
            auto& tx = m.textures[t];
            if (!r.get(tx.slot) || !r.str(tx.path) || !r.get(tx.amount) || !r.get(tx.flags) || !r.get(tx.projection) ||
                !r.get(tx.transform, 12) || !r.get(tx.box_blend))
                return truncated();
        }
    }

    // Meshes
    r.where = "meshes";
    if (!r.count(n, 8 + 16)) return truncated();
    out.meshes.resize(n);
    for (uint32_t i = 0; i < n; ++i) {
        r.where = "mesh " + std::to_string(i);
        auto& m = out.meshes[i];
        uint32_t nv = 0, nt = 0, has_n = 0, has_uv = 0;
        if (!r.get(m.id) || !r.get(nv) || !r.get(nt) || !r.get(has_n) || !r.get(has_uv)) return truncated();
        if (!r.array(m.positions, uint64_t(nv) * 3)) return truncated();
        if (has_n && !r.array(m.normals, uint64_t(nv) * 3)) return truncated();
        if (has_uv && !r.array(m.uvs, uint64_t(nv) * 2)) return truncated();
        if (!r.array(m.indices, uint64_t(nt) * 3)) return truncated();
    }

    // Instances
    r.where = "instances";
    constexpr uint64_t kInstanceBytes = 8 + 8 + 128 + 4 * 5;
    if (!r.count(n, kInstanceBytes)) return truncated();
    out.instances.resize(n);
    for (uint32_t i = 0; i < n; ++i) {
        r.where = "instance " + std::to_string(i);
        auto& inst = out.instances[i];
        auto& d = inst.desc;
        d.struct_size = sizeof d;
        uint32_t visible = 0, cast = 0;
        if (!r.get(inst.id) || !r.get(d.mesh_id) || !r.get(d.transform, 16) || !r.get(d.material_id) ||
            !r.get(d.layer_id) || !r.get(d.object_index) || !r.get(visible) || !r.get(cast))
            return truncated();
        d.visible = int32_t(visible);
        d.cast_shadows = int32_t(cast);
    }

    if (r.remaining() != 0) {
        err = "scene file " + name + ": " + std::to_string(r.remaining()) +
              " unexpected bytes after the last instance (writer/reader layout mismatch?)";
        return false;
    }
    return true;
}

// Stages a loaded scene into a session through the public C API (no clear, no
// commit). On failure `err` names the record and carries rs_last_error().
inline bool stage(rs_session* s, const Scene& scene, std::string& err) {
    auto fail = [&](const std::string& what) {
        err = what + ": " + rs_last_error();
        return false;
    };
    for (const auto& l : scene.layers)
        if (rs_layer_set(s, l.id, &l.desc) != RS_OK) return fail("layer " + std::to_string(l.id));
    std::vector<rs_texture_desc> tex;
    for (const auto& m : scene.materials) {
        tex.clear();
        for (const auto& t : m.textures) {
            rs_texture_desc d{};
            d.struct_size = sizeof d;
            d.slot = t.slot;
            d.path = t.path.c_str();
            d.amount = t.amount;
            d.flags = t.flags;
            d.projection = t.projection;
            std::memcpy(d.transform, t.transform, sizeof d.transform);
            d.box_blend = t.box_blend;
            tex.push_back(d);
        }
        rs_material_desc d = m.desc;
        d.struct_size = sizeof d;
        d.base_color_texture = nullptr;
        d.texture_count = uint32_t(tex.size());
        d.textures = tex.empty() ? nullptr : tex.data();
        if (rs_material_set(s, m.id, &d) != RS_OK) return fail("material " + std::to_string(m.id) + " '" + m.name + "'");
    }
    for (const auto& m : scene.meshes) {
        rs_mesh_desc d{};
        d.struct_size = sizeof d;
        d.positions = m.positions.data();
        d.normals = m.normals.empty() ? nullptr : m.normals.data();
        d.uvs = m.uvs.empty() ? nullptr : m.uvs.data();
        d.vertex_count = uint32_t(m.positions.size() / 3);
        d.indices = m.indices.data();
        d.triangle_count = uint32_t(m.indices.size() / 3);
        if (rs_mesh_set(s, m.id, &d) != RS_OK) return fail("mesh " + std::to_string(m.id));
    }
    for (const auto& i : scene.instances)
        if (rs_instance_set(s, i.id, &i.desc) != RS_OK) return fail("instance " + std::to_string(i.id));
    if (scene.has_camera && rs_camera_set(s, &scene.camera.desc) != RS_OK) return fail("camera");
    if (scene.has_environment) {
        const auto e = scene.environment.api_desc();
        if (rs_environment_set(s, &e) != RS_OK) return fail("environment");
    }
    return true;
}

// load + stage. `keep` (optional) receives the parsed scene, e.g. for its
// camera, environment and bounds.
inline bool read_scene(rs_session* s, const std::filesystem::path& path, Counts* counts, std::string& err,
                       Scene* keep = nullptr) {
    Scene local;
    Scene& scene = keep ? *keep : local;
    if (!load(path, scene, err)) return false;
    if (!stage(s, scene, err)) return false;
    if (counts) *counts = count(scene);
    return true;
}

// Writes `scene` in the version 1 layout. Exists to test the reader; the app
// has its own writer.
inline bool save(const std::filesystem::path& path, const Scene& scene, std::string& err) {
    detail::Writer w(path);
    if (!w.ok()) {
        err = "scene file: cannot create " + detail::utf8(path);
        return false;
    }
    w.raw(kMagic, 8);
    w.put(kVersion);
    w.put(uint32_t(0));

    w.put(uint32_t(scene.has_camera ? 1 : 0));
    if (scene.has_camera) {
        const auto& c = scene.camera.desc;
        w.put(int32_t(c.projection));
        w.put(c.eye, 3), w.put(c.target, 3), w.put(c.up, 3);
        w.put(c.fov_y_deg), w.put(c.ortho_height), w.put(c.lens_shift, 2), w.put(c.near_clip), w.put(c.far_clip);
        w.put(scene.camera.frustum_aspect);
    }

    w.put(uint32_t(scene.has_environment ? 1 : 0));
    if (scene.has_environment) {
        const auto& e = scene.environment;
        const auto& d = e.desc;
        w.put(int32_t(d.kind));
        w.put(d.sky_color, 3), w.put(d.strength), w.put(d.sun_direction, 3), w.put(d.sun_strength),
            w.put(d.sun_angle_deg);
        w.str(e.hdri_path);
        w.put(d.hdri_rotation_deg), w.put(uint32_t(d.ground_shadow_catcher)), w.put(d.ground_mode),
            w.put(d.ground_elevation);
        w.put(uint32_t(e.lights.size()));
        for (const auto& l : e.lights) {
            w.put(l.kind), w.put(l.color, 3), w.put(l.location, 3), w.put(l.direction, 3), w.put(l.u, 3),
                w.put(l.v, 3), w.put(l.power), w.put(l.spot_angle), w.put(l.smooth), w.put(uint32_t(l.cast_shadows));
        }
    }

    w.put(uint32_t(scene.layers.size()));
    for (const auto& l : scene.layers) {
        w.put(l.id), w.put(l.desc.color, 3), w.put(uint32_t(l.desc.visible)), w.put(l.desc.flags);
        w.str(l.full_path);
    }

    w.put(uint32_t(scene.materials.size()));
    for (const auto& m : scene.materials) {
        const auto& d = m.desc;
        w.put(m.id);
        w.str(m.name);
        w.put(d.base_color, 3), w.put(d.metallic), w.put(d.roughness), w.put(d.specular), w.put(d.transmission),
            w.put(d.ior), w.put(d.alpha), w.put(d.emission_color, 3), w.put(d.emission_strength),
            w.put(uint32_t(d.thin_walled)), w.put(d.specular_tint), w.put(d.anisotropic), w.put(d.anisotropic_rotation),
            w.put(d.sheen), w.put(d.sheen_tint), w.put(d.clearcoat), w.put(d.clearcoat_roughness), w.put(d.subsurface),
            w.put(d.subsurface_color, 3), w.put(d.subsurface_radius), w.put(d.displacement_scale),
            w.put(d.displacement_midlevel), w.put(d.displacement_method);
        w.put(uint32_t(m.textures.size()));
        for (const auto& t : m.textures) {
            w.put(t.slot);
            w.str(t.path);
            w.put(t.amount), w.put(t.flags), w.put(t.projection), w.put(t.transform, 12), w.put(t.box_blend);
        }
    }

    w.put(uint32_t(scene.meshes.size()));
    for (const auto& m : scene.meshes) {
        const uint32_t nv = uint32_t(m.positions.size() / 3);
        const bool has_n = !m.normals.empty(), has_uv = !m.uvs.empty();
        w.put(m.id), w.put(nv), w.put(uint32_t(m.indices.size() / 3)), w.put(uint32_t(has_n)), w.put(uint32_t(has_uv));
        w.put(m.positions.data(), size_t(nv) * 3);
        if (has_n) w.put(m.normals.data(), size_t(nv) * 3);
        if (has_uv) w.put(m.uvs.data(), size_t(nv) * 2);
        w.put(m.indices.data(), m.indices.size() / 3 * 3);
    }

    w.put(uint32_t(scene.instances.size()));
    for (const auto& i : scene.instances) {
        const auto& d = i.desc;
        w.put(i.id), w.put(d.mesh_id), w.put(d.transform, 16), w.put(d.material_id), w.put(d.layer_id),
            w.put(d.object_index), w.put(uint32_t(d.visible)), w.put(uint32_t(d.cast_shadows));
    }
    if (!w.close()) {
        err = "scene file: write failed for " + detail::utf8(path);
        return false;
    }
    return true;
}

} // namespace rs_scene
