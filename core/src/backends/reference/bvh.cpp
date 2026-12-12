#include "bvh.h"

#include <algorithm>

namespace rs::ref {

namespace {
constexpr int kBins = 16;
// Bin index of a centroid coordinate; robust to tiny/huge extents and NaN.
inline int bin_of(float c, float lo, double scale) {
    const double f = (double(c) - double(lo)) * scale;
    if (!(f > 0.0)) return 0; // also catches NaN
    return f >= kBins - 1 ? kBins - 1 : int(f);
}
} // namespace

void Bvh::build(const std::vector<Aabb>& boxes, uint32_t max_leaf) {
    nodes.clear();
    prims.clear();
    const uint32_t n = uint32_t(boxes.size());
    if (n == 0) return;
    std::vector<Vec3> cent(n);
    prims.resize(n);
    for (uint32_t i = 0; i < n; ++i) {
        prims[i] = i;
        cent[i] = boxes[i].center();
    }
    nodes.reserve(size_t(2) * n);
    nodes.push_back({});

    struct Task {
        uint32_t node, begin, end, depth;
    };
    std::vector<Task> stack;
    stack.push_back({0, 0, n, 0});

    while (!stack.empty()) {
        Task t = stack.back();
        stack.pop_back();
        Aabb box, cbox;
        for (uint32_t i = t.begin; i < t.end; ++i) {
            box.grow(boxes[prims[i]]);
            cbox.grow(cent[prims[i]]);
        }
        nodes[t.node].box = box;
        const uint32_t count = t.end - t.begin;
        auto make_leaf = [&] {
            nodes[t.node].first = t.begin;
            nodes[t.node].count = count;
        };
        if (count <= max_leaf || t.depth >= 60) {
            make_leaf();
            continue;
        }

        // Binned SAH over the widest centroid axis set; try all three axes.
        float best_cost = kInf;
        int best_axis = -1, best_split = 0;
        const Vec3 ext = cbox.hi - cbox.lo;
        for (int axis = 0; axis < 3; ++axis) {
            if (!(ext[axis] > 0) || !std::isfinite(ext[axis])) continue;
            Aabb bin_box[kBins];
            uint32_t bin_count[kBins] = {};
            const double scale = kBins / double(ext[axis]); // double: tiny extents overflow float
            for (uint32_t i = t.begin; i < t.end; ++i) {
                const int b = bin_of(cent[prims[i]][axis], cbox.lo[axis], scale);
                bin_count[b]++;
                bin_box[b].grow(boxes[prims[i]]);
            }
            float left_area[kBins - 1];
            uint32_t left_count[kBins - 1];
            Aabb acc;
            uint32_t c = 0;
            for (int i = 0; i < kBins - 1; ++i) {
                acc.grow(bin_box[i]);
                c += bin_count[i];
                left_area[i] = acc.area();
                left_count[i] = c;
            }
            acc = Aabb{};
            c = 0;
            for (int i = kBins - 1; i > 0; --i) {
                acc.grow(bin_box[i]);
                c += bin_count[i];
                const float cost = left_area[i - 1] * left_count[i - 1] + acc.area() * c;
                if (left_count[i - 1] > 0 && c > 0 && cost < best_cost) {
                    best_cost = cost;
                    best_axis = axis;
                    best_split = i;
                }
            }
        }

        uint32_t mid;
        const float leaf_cost = box.area() * count;
        if (best_axis < 0) {
            // All centroids coincide: split by index so leaves stay small.
            mid = t.begin + count / 2;
        } else {
            if (best_cost >= leaf_cost && count <= 16) {
                make_leaf();
                continue;
            }
            const double scale = kBins / double(ext[best_axis]);
            auto it = std::partition(prims.begin() + t.begin, prims.begin() + t.end, [&](uint32_t p) {
                return bin_of(cent[p][best_axis], cbox.lo[best_axis], scale) < best_split;
            });
            mid = uint32_t(it - prims.begin());
            if (mid == t.begin || mid == t.end) mid = t.begin + count / 2;
        }
        const uint32_t left = uint32_t(nodes.size());
        nodes.push_back({});
        nodes.push_back({});
        nodes[t.node].first = left;
        nodes[t.node].count = 0;
        stack.push_back({left, t.begin, mid, t.depth + 1});
        stack.push_back({left + 1, mid, t.end, t.depth + 1});
    }
}

std::shared_ptr<MeshBvh> MeshBvh::build(std::shared_ptr<const Mesh> mesh) {
    auto mb = std::make_shared<MeshBvh>();
    mb->mesh = std::move(mesh);
    const auto& pos = mb->mesh->positions;
    const auto& idx = mb->mesh->indices;
    const uint32_t ntri = uint32_t(idx.size() / 3);
    auto vtx = [&](uint32_t i) { return Vec3{pos[3 * i], pos[3 * i + 1], pos[3 * i + 2]}; };
    std::vector<Aabb> boxes;
    boxes.reserve(ntri);
    std::vector<uint32_t> valid;
    valid.reserve(ntri);
    for (uint32_t t = 0; t < ntri; ++t) {
        Vec3 a = vtx(idx[3 * t]), b = vtx(idx[3 * t + 1]), c = vtx(idx[3 * t + 2]);
        if (length(cross(b - a, c - a)) <= 0) continue; // drop degenerate triangles
        Aabb box;
        box.grow(a), box.grow(b), box.grow(c);
        boxes.push_back(box);
        valid.push_back(t);
    }
    mb->bvh.build(boxes);
    mb->tris.resize(valid.size());
    mb->tri_id.resize(valid.size());
    for (size_t i = 0; i < mb->bvh.prims.size(); ++i) {
        const uint32_t t = valid[mb->bvh.prims[i]];
        Vec3 a = vtx(idx[3 * t]), b = vtx(idx[3 * t + 1]), c = vtx(idx[3 * t + 2]);
        mb->tris[i] = {a, b - a, c - a};
        mb->tri_id[i] = t;
        mb->bvh.prims[i] = uint32_t(i); // leaves now index tris[] directly
    }
    return mb;
}

namespace {
// Moller-Trumbore. Returns t or kInf.
inline float intersect_tri(const MeshBvh::Tri& tri, Vec3 o, Vec3 d, float tmin, float tmax, float& u, float& v) {
    const Vec3 p = cross(d, tri.e2);
    const float det = dot(tri.e1, p);
    if (std::fabs(det) < 1e-20f) return kInf;
    const float inv = 1.0f / det;
    const Vec3 s = o - tri.v0;
    u = dot(s, p) * inv;
    if (u < 0.0f || u > 1.0f) return kInf;
    const Vec3 q = cross(s, tri.e1);
    v = dot(d, q) * inv;
    if (v < 0.0f || u + v > 1.0f) return kInf;
    const float t = dot(tri.e2, q) * inv;
    return (t > tmin && t <= tmax) ? t : kInf;
}
} // namespace

bool MeshBvh::intersect(Vec3 o, Vec3 d, float tmin, Hit& best, uint64_t inst_key) const {
    const Vec3 inv = safe_inverse(d);
    bool found = false;
    float tmax = best.t;
    traverse(bvh, o, inv, tmin, tmax, [&](uint32_t p, float& tm) {
        float u, v;
        const float t = intersect_tri(tris[p], o, d, tmin, tm, u, v);
        if (t != kInf && best.improved_by(t, inst_key, tri_id[p])) {
            tm = t;
            best.t = t, best.u = u, best.v = v, best.prim = p;
            best.key_inst = inst_key, best.key_tri = tri_id[p];
            found = true;
        }
        return false;
    });
    return found;
}

bool MeshBvh::occluded(Vec3 o, Vec3 d, float tmin, float tmax) const {
    const Vec3 inv = safe_inverse(d);
    return traverse(bvh, o, inv, tmin, tmax, [&](uint32_t p, float& tm) {
        float u, v;
        return intersect_tri(tris[p], o, d, tmin, tm, u, v) != kInf;
    });
}

Vec3 MeshBvh::normal(const Hit& hit) const {
    const auto& nrm = mesh->normals;
    if (nrm.size() == mesh->positions.size() && !nrm.empty()) {
        const uint32_t t = tri_id[hit.prim];
        const uint32_t* id = &mesh->indices[3 * t];
        auto nv = [&](uint32_t i) { return Vec3{nrm[3 * i], nrm[3 * i + 1], nrm[3 * i + 2]}; };
        const Vec3 n = nv(id[0]) * (1 - hit.u - hit.v) + nv(id[1]) * hit.u + nv(id[2]) * hit.v;
        if (dot(n, n) > 1e-12f) return n;
    }
    return geometric_normal(hit.prim);
}

} // namespace rs::ref
