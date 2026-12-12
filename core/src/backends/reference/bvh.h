// Binned-SAH BVH used twice: per mesh over triangles (BLAS) and per scene
// over instances (TLAS). Instances of one mesh share its BLAS (requirement N5).
#pragma once

#include "backend.h"
#include "ref_math.h"

#include <memory>
#include <vector>

namespace rs::ref {

struct BvhNode {
    Aabb box;
    uint32_t first = 0; // inner: index of left child (right = first + 1); leaf: first primitive
    uint32_t count = 0; // 0 = inner node
};
static_assert(sizeof(BvhNode) == 32);

struct Bvh {
    std::vector<BvhNode> nodes;
    std::vector<uint32_t> prims; // primitive indices in leaf order
    // Builds over primitive boxes with 16-bin SAH on centroids.
    void build(const std::vector<Aabb>& boxes, uint32_t max_leaf = 4);
    Aabb bounds() const { return nodes.empty() ? Aabb{} : nodes[0].box; }
};

struct Hit {
    float t = kInf;
    float u = 0, v = 0;
    uint32_t prim = ~0u;     // leaf-order triangle index in the mesh BVH
    uint32_t inst = ~0u;     // index into the world's instance table
    // Stable tie-break keys so coincident surfaces resolve the same way no
    // matter how the BVHs were built (incremental edit vs fresh load).
    uint64_t key_inst = ~0ull; // scene instance id
    uint32_t key_tri = ~0u;    // source triangle index

    // True if a hit at t with these keys should replace this one.
    bool improved_by(float t2, uint64_t inst2, uint32_t tri2) const {
        if (t2 != t) return t2 < t;
        return inst2 != key_inst ? inst2 < key_inst : tri2 < key_tri;
    }
};

inline Vec3 safe_inverse(Vec3 d) {
    auto inv = [](float x) { return 1.0f / (std::fabs(x) > 1e-20f ? x : std::copysign(1e-20f, x)); };
    return {inv(d.x), inv(d.y), inv(d.z)};
}

// Returns entry distance or kInf if the ray misses the box within [tmin, tmax].
inline float hit_box(const Aabb& b, Vec3 o, Vec3 inv, float tmin, float tmax) {
    float tx1 = (b.lo.x - o.x) * inv.x, tx2 = (b.hi.x - o.x) * inv.x;
    float t0 = std::min(tx1, tx2), t1 = std::max(tx1, tx2);
    float ty1 = (b.lo.y - o.y) * inv.y, ty2 = (b.hi.y - o.y) * inv.y;
    t0 = std::max(t0, std::min(ty1, ty2)), t1 = std::min(t1, std::max(ty1, ty2));
    float tz1 = (b.lo.z - o.z) * inv.z, tz2 = (b.hi.z - o.z) * inv.z;
    t0 = std::max(t0, std::min(tz1, tz2)), t1 = std::min(t1, std::max(tz1, tz2));
    t0 = std::max(t0, tmin), t1 = std::min(t1, tmax);
    return t0 <= t1 ? t0 : kInf;
}

// Generic ordered traversal. leaf(prim_index, ray_tmax&) returns true to stop
// (any-hit queries). Returns true if stopped early.
template <class LeafFn>
bool traverse(const Bvh& bvh, Vec3 o, Vec3 inv, float tmin, float& tmax, LeafFn&& leaf) {
    if (bvh.nodes.empty()) return false;
    uint32_t stack[64];
    int sp = 0;
    if (hit_box(bvh.nodes[0].box, o, inv, tmin, tmax) == kInf) return false;
    uint32_t idx = 0;
    for (;;) {
        const BvhNode& n = bvh.nodes[idx];
        if (n.count) {
            for (uint32_t i = 0; i < n.count; ++i)
                if (leaf(bvh.prims[n.first + i], tmax)) return true;
        } else {
            const uint32_t l = n.first, r = n.first + 1;
            float tl = hit_box(bvh.nodes[l].box, o, inv, tmin, tmax);
            float tr = hit_box(bvh.nodes[r].box, o, inv, tmin, tmax);
            if (tl != kInf && tr != kInf) {
                if (tl <= tr) {
                    if (sp < 64) stack[sp++] = r;
                    idx = l;
                } else {
                    if (sp < 64) stack[sp++] = l;
                    idx = r;
                }
                continue;
            }
            if (tl != kInf) { idx = l; continue; }
            if (tr != kInf) { idx = r; continue; }
        }
        // pop, skipping nodes now farther than the closest hit
        for (;;) {
            if (sp == 0) return false;
            idx = stack[--sp];
            if (hit_box(bvh.nodes[idx].box, o, inv, tmin, tmax) != kInf) break;
        }
    }
}

// Triangle mesh with its own BVH. Triangles are stored in BVH leaf order.
struct MeshBvh {
    struct Tri {
        Vec3 v0, e1, e2;
    };
    std::shared_ptr<const Mesh> mesh; // keeps the source alive for normals
    Bvh bvh;
    std::vector<Tri> tris;       // leaf order
    std::vector<uint32_t> tri_id; // leaf order -> source triangle

    static std::shared_ptr<MeshBvh> build(std::shared_ptr<const Mesh> mesh);
    // Updates `best` (closest hit, ties broken by keys) and returns true if improved.
    // best.t bounds the search (inclusive, so equal-t candidates are compared).
    bool intersect(Vec3 o, Vec3 d, float tmin, Hit& best, uint64_t inst_key) const;
    bool occluded(Vec3 o, Vec3 d, float tmin, float tmax) const;
    // Object-space shading normal for a hit (interpolated if the mesh has normals).
    Vec3 normal(const Hit& hit) const;
    Vec3 geometric_normal(uint32_t prim) const { return cross(tris[prim].e1, tris[prim].e2); }
};

} // namespace rs::ref
