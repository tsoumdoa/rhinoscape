#include "diagram.h"

#include "../parallel.h"

#include <algorithm>
#include <atomic>
#include <cmath>
#include <cstring>
#include <unordered_map>

namespace rs {

// Immutable per-mesh welded vertex and edge-adjacency cache for Line mode.
struct DiagramMesh {
    static constexpr uint32_t kNone = ~0u;
    struct Edge {
        uint32_t u, v;
        uint32_t t0, t1;
        uint32_t extra_begin, extra_count;
    };
    std::vector<std::array<float, 3>> positions;
    std::vector<std::array<uint32_t, 3>> tris;
    std::vector<Edge> edges;
    std::vector<uint32_t> extra_tris;
};

} // namespace rs

namespace rs::diagram {
namespace {

struct Point {
    double x, y, z;
    Point operator-(Point v) const { return {x - v.x, y - v.y, z - v.z}; }
    Point operator+(Point v) const { return {x + v.x, y + v.y, z + v.z}; }
    Point operator*(double a) const { return {x * a, y * a, z * a}; }
    double dot(Point b) const { return x * b.x + y * b.y + z * b.z; }
    Point cross(Point b) const { return {y * b.z - z * b.y, z * b.x - x * b.z, x * b.y - y * b.x}; }
    Point unit() const {
        double len = std::sqrt(dot(*this));
        return len > 0 ? *this * (1 / len) : Point{};
    }
};
Point vec(const std::array<double, 3>& a) { return {a[0], a[1], a[2]}; }

struct PosKey {
    uint32_t x, y, z;
    bool operator==(const PosKey&) const = default;
};
struct PosKeyHash {
    size_t operator()(const PosKey& k) const {
        uint64_t h = k.x * 0x9E3779B97F4A7C15ull;
        h ^= (k.y + 0x7F4A7C15ull + (h << 6) + (h >> 2)) * 0xBF58476D1CE4E5B9ull;
        h ^= (k.z + 0x94D049BB133111EBull + (h << 6) + (h >> 2));
        return size_t(h);
    }
};

inline uint32_t float_bits(float f) {
    f += 0.0f; // canonicalise -0 to +0 to match float == comparison
    uint32_t u;
    std::memcpy(&u, &f, sizeof u);
    return u;
}

const DiagramMesh& diagram_mesh_of(const Mesh& mesh) {
    std::call_once(mesh.cache.diagram_once, [&] {
        auto dm = std::make_shared<DiagramMesh>();
        const size_t nv = mesh.positions.size() / 3;
        const size_t nt = mesh.indices.size() / 3;

        // Weld exact positions within this mesh only so separate coplanar
        // panels still have outlines.
        std::unordered_map<PosKey, uint32_t, PosKeyHash> unique;
        unique.reserve(nv);
        std::vector<uint32_t> ids;
        ids.reserve(nv);
        dm->positions.reserve(nv);
        for (size_t i = 0; i + 2 < mesh.positions.size(); i += 3) {
            const float* p = &mesh.positions[i];
            const PosKey key{float_bits(p[0]), float_bits(p[1]), float_bits(p[2])};
            auto [it, inserted] = unique.try_emplace(key, uint32_t(dm->positions.size()));
            if (inserted) dm->positions.push_back({p[0], p[1], p[2]});
            ids.push_back(it->second);
        }

        // Build welded triangles and flat edge->triangle adjacency.
        dm->tris.reserve(nt);
        std::unordered_map<uint64_t, uint32_t> edge_map;
        edge_map.reserve(nt * 2);
        dm->edges.reserve(nt * 2);
        std::vector<std::vector<uint32_t>> overflow;
        for (size_t i = 0; i + 2 < mesh.indices.size(); i += 3) {
            const uint32_t i0 = mesh.indices[i], i1 = mesh.indices[i + 1], i2 = mesh.indices[i + 2];
            if (i0 >= ids.size() || i1 >= ids.size() || i2 >= ids.size()) continue;
            const uint32_t v[3] = {ids[i0], ids[i1], ids[i2]};
            if (v[0] == v[1] || v[1] == v[2] || v[0] == v[2]) continue;
            const uint32_t ti = uint32_t(dm->tris.size());
            dm->tris.push_back({v[0], v[1], v[2]});
            for (int j = 0; j < 3; ++j) {
                uint32_t u = v[j], w = v[(j + 1) % 3];
                if (u > w) std::swap(u, w);
                const uint64_t ek = (uint64_t(u) << 32) | w;
                auto [it, added] = edge_map.try_emplace(ek, uint32_t(dm->edges.size()));
                if (added) {
                    dm->edges.push_back({u, w, ti, DiagramMesh::kNone, 0, 0});
                } else {
                    auto& e = dm->edges[it->second];
                    if (e.t1 == DiagramMesh::kNone) {
                        e.t1 = ti;
                    } else if (e.extra_count == 0) {
                        e.extra_begin = uint32_t(overflow.size());
                        e.extra_count = 3;
                        overflow.push_back({e.t0, e.t1, ti});
                    } else {
                        overflow[e.extra_begin].push_back(ti);
                        ++e.extra_count;
                    }
                }
            }
        }
        if (!overflow.empty()) {
            size_t total = 0;
            for (const auto& lst : overflow) total += lst.size();
            dm->extra_tris.reserve(total);
            for (auto& e : dm->edges) {
                if (e.extra_count == 0) continue;
                const auto& lst = overflow[e.extra_begin];
                e.extra_begin = uint32_t(dm->extra_tris.size());
                e.extra_count = uint32_t(lst.size());
                dm->extra_tris.insert(dm->extra_tris.end(), lst.begin(), lst.end());
            }
        }
        mesh.cache.diagram = std::move(dm);
    });
    return *mesh.cache.diagram;
}

// In camera space positive Z is forward. Keep doubles through the instance
// and view transforms for models far from the world origin.
struct View {
    const FrameBuffers& frame;
    const Camera& cam;
    Point eye, forward, right, up;
    bool ortho;
    double scale, inv_scale, cx, cy, weight, near_z;
    std::vector<uint8_t> ink;

    View(const FrameBuffers& f, const Camera& c)
        : frame(f), cam(c), eye(vec(c.eye)), forward((vec(c.target) - eye).unit()),
          right(forward.cross(vec(c.up)).unit()), up(right.cross(forward)), ortho(c.projection == RS_PROJ_PARALLEL),
          scale(f.height / (ortho ? c.ortho_height : 2 * std::tan(c.fov_y_deg * 0.008726646259971648))),
          inv_scale(1.0 / scale),
          cx(f.width * 0.5 - f.height * c.lens_shift[0]), cy(f.height * 0.5 + f.height * c.lens_shift[1]),
          weight(std::clamp(f.height / 900.0, 0.9, 3.0)), near_z(std::max(c.near_clip, 1e-6)),
          ink(size_t(f.width) * f.height) {}

    // Composes world-from-local M with camera-from-world into a 3x4 double matrix.
    void compose_transform(const std::array<double, 16>& m, double out[12]) const {
        const double tx = m[3] - eye.x, ty = m[7] - eye.y, tz = m[11] - eye.z;
        const Point axes[3] = {right, up, forward};
        for (int r = 0; r < 3; ++r) {
            const Point& a = axes[r];
            out[r * 4 + 0] = a.x * m[0] + a.y * m[4] + a.z * m[8];
            out[r * 4 + 1] = a.x * m[1] + a.y * m[5] + a.z * m[9];
            out[r * 4 + 2] = a.x * m[2] + a.y * m[6] + a.z * m[10];
            out[r * 4 + 3] = a.x * tx + a.y * ty + a.z * tz;
        }
    }

    bool bounds_visible(const MeshBounds& b, const double c[12]) const {
        if (!b.valid) return false;
        const double margin = 0.74 * weight + 2.0;
        double min_z = INFINITY, max_z = -INFINITY;
        double min_sx = INFINITY, max_sx = -INFINITY;
        double min_sy = INFINITY, max_sy = -INFINITY;
        bool all_in_front = true;
        for (int corner = 0; corner < 8; ++corner) {
            const double lx = (corner & 1) ? b.max[0] : b.min[0];
            const double ly = (corner & 2) ? b.max[1] : b.min[1];
            const double lz = (corner & 4) ? b.max[2] : b.min[2];
            const double px = c[0] * lx + c[1] * ly + c[2] * lz + c[3];
            const double py = c[4] * lx + c[5] * ly + c[6] * lz + c[7];
            const double pz = c[8] * lx + c[9] * ly + c[10] * lz + c[11];
            if (pz < min_z) min_z = pz;
            if (pz > max_z) max_z = pz;
            if (ortho) {
                const double sx = cx + px * scale;
                const double sy = cy - py * scale;
                if (sx < min_sx) min_sx = sx;
                if (sx > max_sx) max_sx = sx;
                if (sy < min_sy) min_sy = sy;
                if (sy > max_sy) max_sy = sy;
            } else if (pz >= near_z) {
                const double s = scale / pz;
                const double sx = cx + px * s;
                const double sy = cy - py * s;
                if (sx < min_sx) min_sx = sx;
                if (sx > max_sx) max_sx = sx;
                if (sy < min_sy) min_sy = sy;
                if (sy > max_sy) max_sy = sy;
            } else {
                all_in_front = false;
            }
        }
        if (max_z < near_z || min_z > cam.far_clip) return false;
        if (ortho || all_in_front) {
            if (max_sx < -margin || min_sx > frame.width + margin) return false;
            if (max_sy < -margin || min_sy > frame.height + margin) return false;
        }
        return true;
    }

    Point project(Point p) const {
        double s = ortho ? scale : scale / p.z;
        return {cx + p.x * s, cy - p.y * s, ortho ? p.z : 1 / p.z};
    }

    // Clip before perspective division. Only walk a narrow band along
    // the major axis, even when an endpoint lies far outside the image.
    void stroke(Point a, Point b, bool outline, bool concurrent) {
        if (a.z > b.z) std::swap(a, b);
        if (b.z < near_z || a.z > cam.far_clip) return;
        if (a.z < near_z) a = a + (b - a) * ((near_z - a.z) / (b.z - a.z));
        if (b.z > cam.far_clip) b = a + (b - a) * ((cam.far_clip - a.z) / (b.z - a.z));
        a = project(a);
        b = project(b);
        const bool steep = std::abs(b.y - a.y) > std::abs(b.x - a.x);
        if (steep) {
            std::swap(a.x, a.y);
            std::swap(b.x, b.y);
        }
        if (a.x > b.x) std::swap(a, b);
        const Point d = b - a;
        const double len2 = d.x * d.x + d.y * d.y;
        if (!(len2 > 1e-8) || !std::isfinite(len2)) return;
        const double radius = (outline ? 0.74 : 0.46) * weight + 0.5;
        const double radius2 = radius * radius;
        const double width = steep ? frame.height : frame.width;
        const double height = steep ? frame.width : frame.height;
        auto bound = [](double v, double limit) { return int(std::clamp(v, 0.0, limit)); };
        const int i_begin = bound(a.x - radius, width);
        const int i_end = bound(b.x + radius + 1, width);
        if (i_begin >= i_end) return;

        const double inv_len2 = 1.0 / len2;
        const double inv_dx = 1.0 / d.x;
        const double bias_k = (1.5 + radius) * inv_scale;
        const float* depth_data = frame.depth.data();
        const uint32_t fw = frame.width;

        for (int i = i_begin; i < i_end; ++i) {
            const double x = i + 0.5;
            const double mid = a.y + d.y * std::clamp((x - a.x) * inv_dx, 0.0, 1.0);
            const int j_begin = bound(mid - 1.5 * radius, height);
            const int j_end = bound(mid + 1.5 * radius + 1, height);
            const double x_ax_dx = (x - a.x) * d.x;
            for (int j = j_begin; j < j_end; ++j) {
                const double y = j + 0.5;
                const double t = std::clamp((x_ax_dx + (y - a.y) * d.y) * inv_len2, 0.0, 1.0);
                const double px = a.x + d.x * t;
                const double py = a.y + d.y * t;
                const double dx = x - px, dy = y - py;
                const double dist2 = dx * dx + dy * dy;
                if (dist2 >= radius2) continue;
                const double alpha = radius - std::sqrt(dist2);
                if (alpha <= 0) continue;
                const uint8_t cov = uint8_t(255.0 * std::min(1.0, alpha) + 0.5);
                const size_t k = steep ? size_t(i) * fw + j : size_t(j) * fw + i;
                if (concurrent) {
                    if (cov <= std::atomic_ref<uint8_t>(ink[k]).load(std::memory_order_relaxed)) continue;
                } else {
                    if (cov <= ink[k]) continue;
                }
                const double pz = a.z + d.z * t;
                const double z = ortho ? pz : 1.0 / pz;
                double distance;
                if (ortho) {
                    distance = z;
                } else {
                    const double rx = ((steep ? y : x) - cx) * inv_scale;
                    const double ry = ((steep ? x : y) - cy) * inv_scale;
                    distance = z * std::sqrt(1.0 + rx * rx + ry * ry);
                }
                // Depth only hides occluded geometry. It never creates edges.
                const double bias = (ortho ? 1.0 : z) * bias_k;
                if (distance > double(depth_data[k]) + bias) continue;
                if (concurrent) {
                    std::atomic_ref<uint8_t> cell(ink[k]);
                    uint8_t cur = cell.load(std::memory_order_relaxed);
                    while (cov > cur && !cell.compare_exchange_weak(cur, cov, std::memory_order_relaxed)) {
                    }
                } else {
                    ink[k] = cov;
                }
            }
        }
    }
};

struct DrawScratch {
    std::vector<Point> points;
    std::vector<Point> tri_n;
    std::vector<uint8_t> tri_flags; // bit 0: valid, bit 1: facing

    // Scratch lives in thread_local storage on long-lived pool workers: release
    // the buffers after an unusually large mesh instead of holding the peak
    // allocation for the life of the process.
    static constexpr size_t kKeepElements = size_t(1) << 16;
    void trim() {
        auto release = [](auto& v) {
            if (v.capacity() > kKeepElements) {
                v.clear();
                v.shrink_to_fit();
            }
        };
        release(points);
        release(tri_n);
        release(tri_flags);
    }
};

void draw_mesh(View& view, const Mesh& mesh, const Instance& instance, DrawScratch& scratch, bool concurrent) {
    double c[12];
    view.compose_transform(instance.transform, c);
    if (!view.bounds_visible(mesh.local_bounds(), c)) return;

    const DiagramMesh& topo = diagram_mesh_of(mesh);
    if (topo.edges.empty()) return;

    const size_t nv = topo.positions.size();
    scratch.points.resize(nv);
    for (size_t i = 0; i < nv; ++i) {
        const auto& p = topo.positions[i];
        scratch.points[i] = {
            c[0] * p[0] + c[1] * p[1] + c[2] * p[2] + c[3],
            c[4] * p[0] + c[5] * p[1] + c[6] * p[2] + c[7],
            c[8] * p[0] + c[9] * p[1] + c[10] * p[2] + c[11],
        };
    }

    const size_t nt = topo.tris.size();
    scratch.tri_n.resize(nt);
    scratch.tri_flags.resize(nt);
    const bool ortho = view.ortho;
    for (size_t t = 0; t < nt; ++t) {
        const auto& tri = topo.tris[t];
        const Point a = scratch.points[tri[0]];
        const Point n = (scratch.points[tri[1]] - a).cross(scratch.points[tri[2]] - a).unit();
        if (n.dot(n) < 0.5) {
            scratch.tri_flags[t] = 0;
            continue;
        }
        scratch.tri_n[t] = n;
        const bool facing = (ortho ? n.z : n.dot(a)) < 0;
        scratch.tri_flags[t] = uint8_t(1u | (facing ? 2u : 0u));
    }

    const auto& pts = scratch.points;
    const auto& tri_n = scratch.tri_n;
    const auto& tri_flags = scratch.tri_flags;
    for (const auto& e : topo.edges) {
        if (e.extra_count == 0) {
            const uint8_t f0 = tri_flags[e.t0];
            if (e.t1 == DiagramMesh::kNone) {
                if (f0 & 1u) view.stroke(pts[e.u], pts[e.v], true, concurrent);
                continue;
            }
            const uint8_t f1 = tri_flags[e.t1];
            const bool v0 = (f0 & 1u) != 0, v1 = (f1 & 1u) != 0;
            if (!v0 && !v1) continue;
            if (v0 != v1) {
                view.stroke(pts[e.u], pts[e.v], true, concurrent);
                continue;
            }
            const double cosine = tri_n[e.t0].dot(tri_n[e.t1]);
            const bool crease = std::abs(cosine) < 0.819152;
            const bool silhouette = ((f0 ^ f1) & 2u) != 0 && cosine > -0.999999;
            if (silhouette || crease) view.stroke(pts[e.u], pts[e.v], silhouette, concurrent);
        } else {
            bool has_ref = false, boundary = true, crease = false, silhouette = false, ref_facing = false;
            Point ref_n{};
            const uint32_t* tris = topo.extra_tris.data() + e.extra_begin;
            for (uint32_t k = 0; k < e.extra_count; ++k) {
                const uint32_t ti = tris[k];
                const uint8_t fl = tri_flags[ti];
                if (!(fl & 1u)) continue;
                const bool facing = (fl & 2u) != 0;
                if (!has_ref) {
                    has_ref = true;
                    ref_n = tri_n[ti];
                    ref_facing = facing;
                } else {
                    boundary = false;
                    const double cosine = ref_n.dot(tri_n[ti]);
                    crease |= std::abs(cosine) < 0.819152;
                    silhouette |= facing != ref_facing && cosine > -0.999999;
                }
            }
            if (has_ref && (boundary || silhouette || crease))
                view.stroke(pts[e.u], pts[e.v], boundary || silhouette, concurrent);
        }
    }
}

// Avoid bleeding contact shadows across object boundaries.
inline float contact_at(const float* ao_data, const float* oid_data, bool has_oid,
                        uint32_t w, uint32_t h, uint32_t x, uint32_t y) {
    const size_t i = size_t(y) * w + x;
    float ao = ao_data[i];
    if (has_oid) {
        const float id = oid_data[i];
        if (id >= 0.0f) {
            float sum = ao;
            int samples = 1;
            if (x > 0 && x + 1 < w && y > 0 && y + 1 < h) {
                const size_t r0 = i - w;
                const size_t r2 = i + w;
                if (oid_data[r0 - 1] == id) { sum += ao_data[r0 - 1]; ++samples; }
                if (oid_data[r0]     == id) { sum += ao_data[r0];     ++samples; }
                if (oid_data[r0 + 1] == id) { sum += ao_data[r0 + 1]; ++samples; }
                if (oid_data[i - 1]  == id) { sum += ao_data[i - 1];  ++samples; }
                if (oid_data[i + 1]  == id) { sum += ao_data[i + 1];  ++samples; }
                if (oid_data[r2 - 1] == id) { sum += ao_data[r2 - 1]; ++samples; }
                if (oid_data[r2]     == id) { sum += ao_data[r2];     ++samples; }
                if (oid_data[r2 + 1] == id) { sum += ao_data[r2 + 1]; ++samples; }
            } else {
                sum = 0.0f;
                samples = 0;
                const uint32_t v0 = y > 0 ? y - 1 : 0;
                const uint32_t v1 = y + 1 < h ? y + 1 : h - 1;
                const uint32_t u0 = x > 0 ? x - 1 : 0;
                const uint32_t u1 = x + 1 < w ? x + 1 : w - 1;
                for (uint32_t v = v0; v <= v1; ++v) {
                    const size_t row = size_t(v) * w;
                    for (uint32_t u = u0; u <= u1; ++u) {
                        const size_t j = row + u;
                        if (oid_data[j] == id) {
                            sum += ao_data[j];
                            ++samples;
                        }
                    }
                }
            }
            ao = sum / float(samples);
        }
    }
    return std::isfinite(ao) ? 1.f - std::clamp(ao, 0.f, 1.f) : 0.f;
}

} // namespace

void line(const SceneSnapshot& scene, const FrameBuffers& f, std::vector<uint8_t>& out, float weight) {
    const size_t count = size_t(f.width) * f.height;
    if (f.depth.size() != count) return;
    View view(f, scene.camera);
    view.weight *= weight;

    struct DrawItem {
        const Instance* inst;
        const Mesh* mesh;
    };
    std::vector<DrawItem> items;
    items.reserve(scene.instances.size());
    for (const auto& [id, inst] : scene.instances) {
        if (!inst.visible) continue;
        auto layer = scene.layers.find(inst.layer_id);
        if (layer != scene.layers.end() && !layer->second.visible) continue;
        auto mesh = scene.meshes.find(inst.mesh_id);
        if (mesh != scene.meshes.end() && mesh->second) items.push_back({&inst, mesh->second.get()});
    }

    // Project and rasterize instances in parallel. Each mesh's topology cache
    // (often a handful of meshes shared by thousands of instances) is built
    // lazily on first use inside the loop; std::call_once in diagram_mesh_of
    // makes concurrent first uses build it exactly once.
    const bool concurrent = items.size() >= 16;
    if (concurrent) {
        parallel_for(uint32_t(items.size()), [&](uint32_t idx) {
            thread_local DrawScratch scratch;
            draw_mesh(view, *items[idx].mesh, *items[idx].inst, scratch, true);
            scratch.trim();
        }, 0, 8);
    } else {
        DrawScratch scratch;
        for (const auto& it : items) draw_mesh(view, *it.mesh, *it.inst, scratch, false);
    }

    // Composite only once at shared edges and intersections.
    constexpr int color[3] = {30, 38, 45};
    const bool has_ao = f.ao.size() == count;
    const bool has_oid = has_ao && f.object_id.size() == count;
    const float* ao_data = has_ao ? f.ao.data() : nullptr;
    const float* oid_data = has_oid ? f.object_id.data() : nullptr;
    const float* depth_data = f.depth.data();
    const uint8_t* ink_data = view.ink.data();
    const float ao_weight = 0.12f + 0.16f * std::min(1.f, f.samples / 8.f);
    const uint32_t w = f.width, h = f.height;

    parallel_for(h, [&](uint32_t y) {
        const size_t row = size_t(y) * w;
        for (uint32_t x = 0; x < w; ++x) {
            const size_t i = row + x;
            const int ink = ink_data[i];
            uint8_t* p = out.data() + i * 4;
            if (!std::isfinite(depth_data[i])) {
                p[0] = p[1] = p[2] = p[3];
            } else if (has_ao) {
                const float shadow = 1.f - ao_weight * contact_at(ao_data, oid_data, has_oid, w, h, x, y);
                p[0] = uint8_t(p[0] * shadow + 0.5f);
                p[1] = uint8_t(p[1] * shadow + 0.5f);
                p[2] = uint8_t(p[2] * shadow + 0.5f);
            }
            if (!ink) continue;
            const int inv_ink = 255 - ink;
            p[0] = uint8_t((p[0] * inv_ink + color[0] * ink + 127) / 255);
            p[1] = uint8_t((p[1] * inv_ink + color[1] * ink + 127) / 255);
            p[2] = uint8_t((p[2] * inv_ink + color[2] * ink + 127) / 255);
            p[3] = uint8_t(ink + (p[3] * inv_ink + 127) / 255);
        }
    }, 0, 16);
}

void clay(const FrameBuffers& f, std::vector<uint8_t>& out) {
    const size_t count = size_t(f.width) * f.height;
    if (f.ao.size() != count || f.depth.size() != count) return;
    const bool has_normal = f.normal.size() == 4 * count;
    const bool has_oid = f.object_id.size() == count;
    const float* normal_data = has_normal ? f.normal.data() : nullptr;
    const float* ao_data = f.ao.data();
    const float* oid_data = has_oid ? f.object_id.data() : nullptr;
    const float* depth_data = f.depth.data();
    const float strength = 0.32f * std::min(1.f, f.samples / 8.f);
    const uint32_t w = f.width, h = f.height;

    parallel_for(h, [&](uint32_t y) {
        const size_t row = size_t(y) * w;
        for (uint32_t x = 0; x < w; ++x) {
            const size_t i = row + x;
            uint8_t* p = out.data() + i * 4;
            float value;
            if (std::isfinite(depth_data[i])) {
                float fill = 0.f;
                if (has_normal) {
                    const float* n = normal_data + 4 * i;
                    fill = std::clamp(-0.54f * n[0] - 0.24f * n[1] + 0.8f * n[2], -1.f, 1.f);
                }
                const float luma = 0.2126f * p[0] + 0.7152f * p[1] + 0.0722f * p[2];
                const float plaster = 0.65f * luma + (0.35f + 0.18f * fill) * p[3];
                value = std::min(0.95f * p[3], plaster) *
                        (1.f - strength * contact_at(ao_data, oid_data, has_oid, w, h, x, y));
            } else {
                value = 0.985f * p[3];
            }
            p[0] = uint8_t(value + 0.5f);
            p[1] = uint8_t(value * 0.992f + 0.5f);
            p[2] = uint8_t(value * 0.972f + 0.5f);
        }
    }, 0, 16);
}

void paper(const FrameBuffers& f, std::vector<uint8_t>& out) {
    static constexpr uint8_t height[] = {
#include "paper_data.inc"
    };
    static_assert(sizeof(height) == 1024 * 600);
    // Transposed copy (1024 rows x 600 cols) so the rotated fibre sample reads
    // sequentially along each scanline instead of striding 1024 bytes per pixel.
    static const std::vector<uint8_t> height_t = [] {
        std::vector<uint8_t> t(1024 * 600);
        for (size_t r = 0; r < 600; ++r)
            for (size_t c = 0; c < 1024; ++c)
                t[c * 600 + r] = height[r * 1024 + c];
        return t;
    }();
    const size_t count = size_t(f.width) * f.height;
    const bool has_depth = f.depth.size() == count;
    // Clay shading needs AO and depth; without them (as clay() would do) the
    // paper texture is applied over the incoming pixels unshaded.
    const bool shade = has_depth && f.ao.size() == count;
    const bool has_normal = f.normal.size() == 4 * count;
    const bool has_oid = f.object_id.size() == count;
    const float* normal_data = has_normal ? f.normal.data() : nullptr;
    const float* ao_data = shade ? f.ao.data() : nullptr;
    const float* oid_data = has_oid ? f.object_id.data() : nullptr;
    const float* depth_data = has_depth ? f.depth.data() : nullptr;
    const float strength = 0.32f * std::min(1.f, f.samples / 8.f);
    const uint32_t w = f.width, h = f.height;

    // Single pass: clay (when AO and depth exist) fused with the paper texture.
    // Two offset, differently oriented samples break up repetition on large
    // sheets and anchor grain to the image.
    parallel_for(h, [&](uint32_t y) {
        const size_t row = size_t(y) * w;
        const float v = (y + 0.5f) / float(h);
        const float sky_wash = std::max(0.f, 1.f - 1.45f * v);
        const uint8_t* h_row = height + size_t(y % 600) * 1024;
        const uint8_t* ht_row = height_t.data() + size_t((y + 307u) & 1023u) * 600;
        uint32_t x600 = 113u;
        for (uint32_t x = 0; x < w; ++x) {
            const size_t i = row + x;
            uint8_t* p = out.data() + 4 * i;
            const uint8_t alpha_u8 = p[3];
            if (!alpha_u8) {
                p[0] = p[1] = p[2] = 0;
                if (++x600 == 600u) x600 = 0u;
                continue;
            }
            // Without depth there is no sky to wash: treat every pixel as geometry.
            const bool is_geo = !depth_data || std::isfinite(depth_data[i]);
            float value;
            if (!shade) {
                value = p[0];
            } else if (is_geo) {
                float fill = 0.f;
                if (has_normal) {
                    const float* n = normal_data + 4 * i;
                    fill = std::clamp(-0.54f * n[0] - 0.24f * n[1] + 0.8f * n[2], -1.f, 1.f);
                }
                const float luma = 0.2126f * p[0] + 0.7152f * p[1] + 0.0722f * p[2];
                const float plaster = 0.65f * luma + (0.35f + 0.18f * fill) * alpha_u8;
                value = std::min(0.95f * alpha_u8, plaster) *
                        (1.f - strength * contact_at(ao_data, oid_data, has_oid, w, h, x, y));
            } else {
                value = 0.985f * alpha_u8;
            }
            const uint8_t clay_r = uint8_t(value + 0.5f);
            const float fibre = (float(h_row[x & 1023u]) - 152.f) * 0.19f +
                                (float(ht_row[x600]) - 152.f) * 0.09f;
            if (++x600 == 600u) x600 = 0u;
            const float a = alpha_u8 * (1.f / 255.f);
            const float tone = float(clay_r) / a;
            const float wash = is_geo ? 0.f : sky_wash;
            // Warm rag paper, with a blue-grey wash grading into the horizon.
            const float base = tone * 0.94f + 6.f + fibre;
            p[0] = uint8_t(a * std::clamp(base + 7.f - 49.f * wash, 0.f, 255.f) + 0.5f);
            p[1] = uint8_t(a * std::clamp(base - 3.f - 22.f * wash, 0.f, 255.f) + 0.5f);
            p[2] = uint8_t(a * std::clamp(base - 21.f + 2.f * wash, 0.f, 255.f) + 0.5f);
        }
    }, 0, 16);
}

void muted(std::vector<uint8_t>& out) {
    const uint32_t pixels = uint32_t(out.size() / 4);
    uint8_t* data = out.data();
    parallel_for(pixels, [&](uint32_t idx) {
        uint8_t* p = data + size_t(idx) * 4;
        const float grey = 0.2126f * p[0] + 0.7152f * p[1] + 0.0722f * p[2];
        const float lift = 0.115f * p[3] + 0.5f;
        const float g_part = 0.84f * 0.52f * grey + lift;
        p[0] = uint8_t(0.84f * 0.48f * p[0] + g_part);
        p[1] = uint8_t(0.84f * 0.48f * p[1] + g_part);
        p[2] = uint8_t(0.84f * 0.48f * p[2] + g_part);
    }, 0, 4096);
}

} // namespace rs::diagram
