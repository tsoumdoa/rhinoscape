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
    double r_outline = 0.74, r_crease = 0.46; // stroke radius per unit weight
    std::vector<uint8_t> ink;

    View(const FrameBuffers& f, const Camera& c, bool with_ink = true)
        : frame(f), cam(c), eye(vec(c.eye)), forward((vec(c.target) - eye).unit()),
          right(forward.cross(vec(c.up)).unit()), up(right.cross(forward)), ortho(c.projection == RS_PROJ_PARALLEL),
          scale(f.height / (ortho ? c.ortho_height : 2 * std::tan(c.fov_y_deg * 0.008726646259971648))),
          inv_scale(1.0 / scale),
          cx(f.width * 0.5 - f.height * c.lens_shift[0]), cy(f.height * 0.5 + f.height * c.lens_shift[1]),
          weight(std::clamp(f.height / 900.0, 0.9, 3.0)), near_z(std::max(c.near_clip, 1e-6)),
          ink(with_ink ? size_t(f.width) * f.height : 0) {}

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
        const double radius = (outline ? r_outline : r_crease) * weight + 0.5;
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

// Classifies the mesh edges seen from the view and calls sink(u, v, outline)
// for every edge to draw (welded vertex ids into scratch.points, camera space).
// Outline: boundary or silhouette; otherwise a crease. Returns the topology,
// or null when the instance is culled.
template <class Sink>
const DiagramMesh* classify_edges(const View& view, const Mesh& mesh, const Instance& instance, DrawScratch& scratch,
                                  Sink&& sink) {
    double c[12];
    view.compose_transform(instance.transform, c);
    if (!view.bounds_visible(mesh.local_bounds(), c)) return nullptr;

    const DiagramMesh& topo = diagram_mesh_of(mesh);
    if (topo.edges.empty()) return nullptr;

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

    const auto& tri_n = scratch.tri_n;
    const auto& tri_flags = scratch.tri_flags;
    for (const auto& e : topo.edges) {
        if (e.extra_count == 0) {
            const uint8_t f0 = tri_flags[e.t0];
            if (e.t1 == DiagramMesh::kNone) {
                if (f0 & 1u) sink(e.u, e.v, true);
                continue;
            }
            const uint8_t f1 = tri_flags[e.t1];
            const bool v0 = (f0 & 1u) != 0, v1 = (f1 & 1u) != 0;
            if (!v0 && !v1) continue;
            if (v0 != v1) {
                sink(e.u, e.v, true);
                continue;
            }
            const double cosine = tri_n[e.t0].dot(tri_n[e.t1]);
            const bool crease = std::abs(cosine) < 0.819152;
            const bool silhouette = ((f0 ^ f1) & 2u) != 0 && cosine > -0.999999;
            if (silhouette || crease) sink(e.u, e.v, silhouette);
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
                sink(e.u, e.v, boundary || silhouette);
        }
    }
    return &topo;
}

void draw_mesh(View& view, const Mesh& mesh, const Instance& instance, DrawScratch& scratch, bool concurrent) {
    const auto& pts = scratch.points;
    classify_edges(view, mesh, instance, scratch,
                   [&](uint32_t u, uint32_t v, bool outline) { view.stroke(pts[u], pts[v], outline, concurrent); });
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

struct DrawItem {
    uint64_t id;
    const Instance* inst;
    const Mesh* mesh;
};

std::vector<DrawItem> visible_items(const SceneSnapshot& scene) {
    std::vector<DrawItem> items;
    items.reserve(scene.instances.size());
    for (const auto& [id, inst] : scene.instances) {
        if (!inst.visible) continue;
        auto layer = scene.layers.find(inst.layer_id);
        if (layer != scene.layers.end() && !layer->second.visible) continue;
        auto mesh = scene.meshes.find(inst.mesh_id);
        if (mesh != scene.meshes.end() && mesh->second) items.push_back({id, &inst, mesh->second.get()});
    }
    return items;
}

// Rasterizes the visible mesh edges into view.ink (max coverage per pixel).
void draw_edges(View& view, const SceneSnapshot& scene) {
    const std::vector<DrawItem> items = visible_items(scene);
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
}

inline uint32_t mix32(uint32_t h) {
    h ^= h >> 16;
    h *= 0x7feb352du;
    h ^= h >> 15;
    h *= 0x846ca68bu;
    h ^= h >> 16;
    return h;
}

// ---- stroke chains (Sketch and Blueprint) ----

struct ChainScratch {
    static constexpr uint32_t kNone = ~0u;
    std::vector<uint32_t> eu, ev;   // drawn edges, welded vertex ids
    std::vector<uint8_t> eo, used;  // outline flag, consumed by a chain
    std::vector<uint32_t> head;     // per vertex: first incidence, kNone when untouched
    std::vector<uint32_t> next, inc_edge;
    std::vector<uint32_t> fwd_v, bwd_v;
    std::vector<uint8_t> fwd_o, bwd_o;
    std::vector<uint32_t> chain_v;  // vertex ids of the current chain
    std::vector<uint8_t> chain_o;   // outline flag of the segment starting at each vertex
    DrawScratch draw;
};

struct StrokeBuilder {
    const View& view;
    double margin;
    std::vector<StrokePoint>& points;
    std::vector<Stroke>& strokes;
    Stroke cur{};
    bool open = false;

    void finish(bool cut) {
        if (!open) return;
        open = false;
        cur.count = uint32_t(points.size()) - cur.begin;
        if (cut) cur.flags |= Stroke::kCutEnd;
        if (cur.count >= 2) strokes.push_back(cur);
        else points.resize(cur.begin);
    }
    void begin(const StrokePoint& p, uint32_t seed, uint32_t object, bool cut) {
        cur = {};
        cur.begin = uint32_t(points.size());
        cur.seed = seed;
        cur.object = object;
        cur.flags = cut ? Stroke::kCutStart : 0;
        points.push_back(p);
        open = true;
    }
    StrokePoint screen(Point c, float outline) const {
        const Point s = view.project(c);
        return {float(s.x), float(s.y), s.z, outline};
    }
    // One camera-space segment of a chain. Clips to the near and far planes,
    // then to the image (with a margin), and starts a new stroke at every cut.
    void segment(Point a, Point b, float outline, uint32_t seed, uint32_t object) {
        const double near_z = view.near_z, far_z = view.cam.far_clip;
        bool cut_a = false, cut_b = false;
        if (a.z < near_z && b.z < near_z) return finish(true);
        if (a.z > far_z && b.z > far_z) return finish(true);
        auto lerp = [](Point p, Point q, double t) { return p + (q - p) * t; };
        if (a.z < near_z) a = lerp(a, b, (near_z - a.z) / (b.z - a.z)), cut_a = true;
        else if (a.z > far_z) a = lerp(a, b, (far_z - a.z) / (b.z - a.z)), cut_a = true;
        if (b.z < near_z) b = lerp(b, a, (near_z - b.z) / (a.z - b.z)), cut_b = true;
        else if (b.z > far_z) b = lerp(b, a, (far_z - b.z) / (a.z - b.z)), cut_b = true;
        StrokePoint pa = screen(a, outline), pb = screen(b, outline);
        // Liang-Barsky against the image rectangle plus margin. The depth
        // attribute (1/z or z) is affine in screen space.
        const double x0 = -margin, y0 = -margin, x1 = view.frame.width + margin, y1 = view.frame.height + margin;
        const double dx = double(pb.x) - pa.x, dy = double(pb.y) - pa.y;
        double t0 = 0, t1 = 1;
        auto clip = [&](double p, double q) {
            if (p == 0) return q >= 0;
            const double r = q / p;
            if (p < 0) {
                if (r > t1) return false;
                if (r > t0) t0 = r;
            } else {
                if (r < t0) return false;
                if (r < t1) t1 = r;
            }
            return true;
        };
        if (!std::isfinite(dx) || !std::isfinite(dy) ||
            !(clip(-dx, pa.x - x0) && clip(dx, x1 - pa.x) && clip(-dy, pa.y - y0) && clip(dy, y1 - pa.y)))
            return finish(true);
        auto at = [&](double t) {
            return StrokePoint{float(pa.x + dx * t), float(pa.y + dy * t), pa.w + (pb.w - pa.w) * t, outline};
        };
        if (t0 > 0) pa = at(t0), cut_a = true;
        if (t1 < 1) pb = at(t1), cut_b = true;
        if (!open || cut_a) {
            finish(cut_a);
            begin(pa, mix32(seed + uint32_t(strokes.size()) * 0x9E3779B9u), object, cut_a);
        } else {
            points.back().outline = outline;
        }
        points.push_back(pb);
        if (cut_b) finish(true);
    }
};

void extract_instance(const View& view, const DrawItem& item, ChainScratch& cs, double margin,
                      std::vector<StrokePoint>& points, std::vector<Stroke>& strokes) {
    cs.eu.clear();
    cs.ev.clear();
    cs.eo.clear();
    const DiagramMesh* topo = classify_edges(view, *item.mesh, *item.inst, cs.draw, [&](uint32_t u, uint32_t v, bool o) {
        cs.eu.push_back(u);
        cs.ev.push_back(v);
        cs.eo.push_back(o ? 1 : 0);
    });
    if (!topo || cs.eu.empty()) return;
    const auto& pts = cs.draw.points;
    const size_t ne = cs.eu.size();
    if (cs.head.size() < topo->positions.size()) cs.head.resize(topo->positions.size(), ChainScratch::kNone);
    cs.next.resize(2 * ne);
    cs.inc_edge.resize(2 * ne);
    cs.used.assign(ne, 0);
    for (uint32_t e = 0; e < ne; ++e) {
        for (int k = 0; k < 2; ++k) {
            const uint32_t v = k ? cs.ev[e] : cs.eu[e];
            const uint32_t slot = 2 * e + k;
            cs.inc_edge[slot] = e;
            cs.next[slot] = cs.head[v];
            cs.head[v] = slot;
        }
    }
    // Continue a chain through a vertex along the straightest unused edge
    // within 40 degrees, so long lines split by triangulation and tessellated
    // curves become one stroke; sharper turns end the stroke (a corner).
    auto extend = [&](uint32_t start, uint32_t prev, uint32_t cur, std::vector<uint32_t>& vs, std::vector<uint8_t>& os) {
        bool closed = false;
        for (;;) {
            const Point dir = (pts[cur] - pts[prev]).unit();
            uint32_t best = ChainScratch::kNone, best_v = 0;
            double best_cos = 0.766;
            for (uint32_t slot = cs.head[cur]; slot != ChainScratch::kNone; slot = cs.next[slot]) {
                const uint32_t e = cs.inc_edge[slot];
                if (cs.used[e]) continue;
                const uint32_t other = cs.eu[e] == cur ? cs.ev[e] : cs.eu[e];
                const double c = dir.dot((pts[other] - pts[cur]).unit());
                if (c > best_cos) best_cos = c, best = e, best_v = other;
            }
            if (best == ChainScratch::kNone) break;
            cs.used[best] = 1;
            os.push_back(cs.eo[best]);
            vs.push_back(best_v);
            if (best_v == start) {
                closed = true;
                break;
            }
            prev = cur;
            cur = best_v;
        }
        return closed;
    };
    const uint32_t object = item.inst->object_index;
    const uint32_t id_seed = mix32(uint32_t(item.id) ^ mix32(uint32_t(item.id >> 32) + 0x632BE5ABu));
    StrokeBuilder sb{view, margin, points, strokes};
    for (uint32_t e = 0; e < ne; ++e) {
        if (cs.used[e]) continue;
        cs.used[e] = 1;
        const uint32_t u = cs.eu[e], v = cs.ev[e];
        cs.fwd_v.assign({v});
        cs.fwd_o.assign({cs.eo[e]});
        cs.bwd_v.clear();
        cs.bwd_o.clear();
        const bool closed = extend(u, u, v, cs.fwd_v, cs.fwd_o);
        if (!closed) extend(v, v, u, cs.bwd_v, cs.bwd_o);
        // Chain = reverse(bwd) + u + fwd. Segment flags follow their start vertex.
        cs.chain_v.clear();
        cs.chain_o.clear();
        for (size_t k = cs.bwd_v.size(); k-- > 0;) {
            cs.chain_v.push_back(cs.bwd_v[k]);
            cs.chain_o.push_back(cs.bwd_o[k]);
        }
        cs.chain_v.push_back(u);
        for (size_t k = 0; k < cs.fwd_v.size(); ++k) {
            cs.chain_o.push_back(cs.fwd_o[k]);
            cs.chain_v.push_back(cs.fwd_v[k]);
        }
        const uint32_t seed = mix32(id_seed + 0x9E3779B9u * (e + 1));
        const size_t first_stroke = strokes.size();
        for (size_t k = 0; k + 1 < cs.chain_v.size(); ++k)
            sb.segment(pts[cs.chain_v[k]], pts[cs.chain_v[k + 1]], cs.chain_o[k] ? 1.f : 0.f, seed, object);
        sb.finish(false);
        if (closed && strokes.size() == first_stroke + 1) strokes.back().flags |= Stroke::kClosed;
    }
    for (uint32_t e = 0; e < ne; ++e) cs.head[cs.eu[e]] = cs.head[cs.ev[e]] = ChainScratch::kNone;
}

} // namespace

float contact_shadow(const float* ao, const float* object_id, uint32_t width, uint32_t height, uint32_t x, uint32_t y) {
    return contact_at(ao, object_id, object_id != nullptr, width, height, x, y);
}

std::vector<uint8_t> edge_coverage(const SceneSnapshot& scene, const FrameBuffers& f, float weight, float outline_radius,
                                   float crease_radius) {
    const size_t count = size_t(f.width) * f.height;
    if (f.depth.size() != count) return {};
    View view(f, scene.camera);
    view.weight *= weight;
    view.r_outline = outline_radius;
    view.r_crease = crease_radius;
    draw_edges(view, scene);
    return std::move(view.ink);
}

StrokeSet extract_strokes(const SceneSnapshot& scene, uint32_t width, uint32_t height, double margin) {
    StrokeSet set;
    set.width = width;
    set.height = height;
    FrameBuffers dims; // View reads only the size
    dims.width = width;
    dims.height = height;
    const View view(dims, scene.camera, false);
    set.ortho = view.ortho;
    set.cx = view.cx;
    set.cy = view.cy;
    set.inv_scale = view.inv_scale;
    if (width == 0 || height == 0) return set;
    const std::vector<DrawItem> items = visible_items(scene);
    struct Out {
        std::vector<StrokePoint> points;
        std::vector<Stroke> strokes;
    };
    std::vector<Out> outs(items.size());
    parallel_for(uint32_t(items.size()), [&](uint32_t idx) {
        thread_local ChainScratch cs;
        extract_instance(view, items[idx], cs, margin, outs[idx].points, outs[idx].strokes);
        cs.draw.trim();
    }, 0, 8);
    size_t np = 0, ns = 0;
    for (const auto& o : outs) np += o.points.size(), ns += o.strokes.size();
    set.points.reserve(np);
    set.strokes.reserve(ns);
    for (auto& o : outs) {
        const uint32_t base = uint32_t(set.points.size());
        set.points.insert(set.points.end(), o.points.begin(), o.points.end());
        for (Stroke st : o.strokes) {
            st.begin += base;
            set.strokes.push_back(st);
        }
    }
    return set;
}

void line(const SceneSnapshot& scene, const FrameBuffers& f, std::vector<uint8_t>& out, float weight, float opacity) {
    const size_t count = size_t(f.width) * f.height;
    if (f.depth.size() != count) return;
    View view(f, scene.camera, opacity > 0);
    view.weight *= weight;
    if (opacity > 0) draw_edges(view, scene);
    const int ink_scale = int(std::clamp(opacity, 0.f, 1.f) * 256.f + 0.5f); // 256 = opaque ink

    // Composite only once at shared edges and intersections.
    constexpr int color[3] = {30, 38, 45};
    const bool has_ao = f.ao.size() == count;
    const bool has_oid = has_ao && f.object_id.size() == count;
    const float* ao_data = has_ao ? f.ao.data() : nullptr;
    const float* oid_data = has_oid ? f.object_id.data() : nullptr;
    const float* depth_data = f.depth.data();
    const uint8_t* ink_data = view.ink.empty() ? nullptr : view.ink.data();
    const float ao_weight = 0.12f + 0.16f * std::min(1.f, f.samples / 8.f);
    const uint32_t w = f.width, h = f.height;

    parallel_for(h, [&](uint32_t y) {
        const size_t row = size_t(y) * w;
        for (uint32_t x = 0; x < w; ++x) {
            const size_t i = row + x;
            uint8_t* p = out.data() + i * 4;
            if (!std::isfinite(depth_data[i])) {
                // Paper white behind the model. A partly covered pixel whose
                // depth sample missed the model keeps the fill repair_fringe gave it.
                if (p[3] == 255 || p[3] == 0) p[0] = p[1] = p[2] = p[3];
            } else if (has_ao) {
                const float shadow = 1.f - ao_weight * contact_at(ao_data, oid_data, has_oid, w, h, x, y);
                p[0] = uint8_t(p[0] * shadow + 0.5f);
                p[1] = uint8_t(p[1] * shadow + 0.5f);
                p[2] = uint8_t(p[2] * shadow + 0.5f);
            }
            if (!ink_data) continue;
            const int ink = ink_scale == 256 ? ink_data[i] : (ink_data[i] * ink_scale + 128) >> 8;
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
