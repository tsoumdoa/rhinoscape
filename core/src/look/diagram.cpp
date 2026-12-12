#include "diagram.h"

#include <algorithm>
#include <cmath>
#include <map>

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

// In camera space positive Z is forward. Keep doubles through the instance
// and view transforms for models far from the world origin.
struct View {
    const FrameBuffers& frame;
    const Camera& cam;
    Point eye, forward, right, up;
    bool ortho;
    double scale, cx, cy, weight;
    std::vector<uint8_t> ink;

    View(const FrameBuffers& f, const Camera& c)
        : frame(f), cam(c), eye(vec(c.eye)), forward((vec(c.target) - eye).unit()),
          right(forward.cross(vec(c.up)).unit()), up(right.cross(forward)), ortho(c.projection == RS_PROJ_PARALLEL),
          scale(f.height / (ortho ? c.ortho_height : 2 * std::tan(c.fov_y_deg * 0.008726646259971648))),
          cx(f.width * 0.5 - f.height * c.lens_shift[0]), cy(f.height * 0.5 + f.height * c.lens_shift[1]),
          weight(std::clamp(f.height / 900.0, 0.9, 3.0)), ink(size_t(f.width) * f.height) {}

    Point camera_space(const std::array<double, 16>& m, const float* p) const {
        auto row = [&](int i) { return p[0] * m[i] + p[1] * m[i + 1] + p[2] * m[i + 2] + m[i + 3]; };
        Point v = Point{row(0), row(4), row(8)} - eye;
        return {v.dot(right), v.dot(up), v.dot(forward)};
    }

    Point project(Point p) const {
        double s = ortho ? scale : scale / p.z;
        return {cx + p.x * s, cy - p.y * s, ortho ? p.z : 1 / p.z};
    }

    // Clip before perspective division. Only walk a narrow band along
    // the major axis, even when an endpoint lies far outside the image.
    void stroke(Point a, Point b, bool outline) {
        if (a.z > b.z) std::swap(a, b);
        double near_z = std::max(cam.near_clip, 1e-6);
        if (b.z < near_z || a.z > cam.far_clip) return;
        if (a.z < near_z) a = a + (b - a) * ((near_z - a.z) / (b.z - a.z));
        if (b.z > cam.far_clip) b = a + (b - a) * ((cam.far_clip - a.z) / (b.z - a.z));
        a = project(a);
        b = project(b);
        bool steep = std::abs(b.y - a.y) > std::abs(b.x - a.x);
        if (steep) {
            std::swap(a.x, a.y);
            std::swap(b.x, b.y);
        }
        if (a.x > b.x) std::swap(a, b);
        Point d = b - a;
        double len2 = d.x * d.x + d.y * d.y;
        if (!(len2 > 1e-8) || !std::isfinite(len2)) return;
        double radius = (outline ? 0.74 : 0.46) * weight + 0.5;
        const double width = steep ? frame.height : frame.width;
        const double height = steep ? frame.width : frame.height;
        auto bound = [](double v, double limit) { return int(std::clamp(v, 0.0, limit)); };
        int end = bound(b.x + radius + 1, width);
        for (int i = bound(a.x - radius, width); i < end; ++i) {
            double x = i + 0.5;
            double mid = a.y + d.y * std::clamp((x - a.x) / d.x, 0.0, 1.0);
            int last = bound(mid + 1.5 * radius + 1, height);
            for (int j = bound(mid - 1.5 * radius, height); j < last; ++j) {
                double y = j + 0.5;
                double t = std::clamp(((x - a.x) * d.x + (y - a.y) * d.y) / len2, 0.0, 1.0);
                Point p = a + d * t;
                double dx = x - p.x, dy = y - p.y;
                double alpha = radius - std::sqrt(dx * dx + dy * dy);
                if (alpha <= 0) continue;
                size_t k = steep ? size_t(i) * frame.width + j : size_t(j) * frame.width + i;
                double z = ortho ? p.z : 1 / p.z;
                double rx = ((steep ? y : x) - cx) / scale, ry = ((steep ? x : y) - cy) / scale;
                double distance = ortho ? z : z * std::sqrt(1 + rx * rx + ry * ry);
                // Depth only hides occluded geometry. It never creates edges.
                double bias = (ortho ? 1 : z) * (1.5 + radius) / scale;
                if (distance > frame.depth[k] + bias) continue;
                ink[k] = std::max(ink[k], uint8_t(255 * std::min(1.0, alpha) + 0.5));
            }
        }
    }
};

struct Edge {
    Point normal;
    bool facing;
    bool boundary = true, crease = false, silhouette = false;
};

void draw_mesh(View& view, const Mesh& mesh, const Instance& instance) {
    // Rhino can split vertices at a normal or UV seam. Weld exact positions
    // within this mesh only so separate coplanar panels still have outlines.
    std::map<std::array<float, 3>, uint32_t> unique;
    std::vector<Point> points;
    std::vector<uint32_t> ids;
    ids.reserve(mesh.positions.size() / 3);
    for (size_t i = 0; i + 2 < mesh.positions.size(); i += 3) {
        const float* p = &mesh.positions[i];
        auto [it, inserted] = unique.emplace(std::array<float, 3>{p[0], p[1], p[2]}, uint32_t(points.size()));
        if (inserted) points.push_back(view.camera_space(instance.transform, p));
        ids.push_back(it->second);
    }

    std::unordered_map<uint64_t, Edge> edges;
    for (size_t i = 0; i + 2 < mesh.indices.size(); i += 3) {
        uint32_t v[3] = {ids[mesh.indices[i]], ids[mesh.indices[i + 1]], ids[mesh.indices[i + 2]]};
        Point a = points[v[0]];
        Point n = (points[v[1]] - a).cross(points[v[2]] - a).unit();
        if (n.dot(n) < 0.5) continue;
        bool facing = (view.ortho ? n.z : n.dot(a)) < 0;
        for (int j = 0; j < 3; ++j) {
            uint32_t u = v[j], w = v[(j + 1) % 3];
            if (u > w) std::swap(u, w);
            auto [it, added] = edges.try_emplace((uint64_t(u) << 32) | w, Edge{n, facing});
            if (added) continue;
            Edge& e = it->second;
            e.boundary = false;
            double cosine = e.normal.dot(n);
            e.crease |= std::abs(cosine) < 0.819152; // 35 degrees
            e.silhouette |= facing != e.facing && cosine > -0.999999;
        }
    }
    for (const auto& [id, e] : edges)
        if (e.boundary || e.silhouette || e.crease)
            view.stroke(points[id >> 32], points[uint32_t(id)], e.boundary || e.silhouette);
}

// Avoid bleeding contact shadows across object boundaries.
float contact(const FrameBuffers& f, size_t i) {
    float ao = f.ao[i];
    if (f.object_id.size() == f.ao.size() && f.object_id[i] >= 0) {
        int x = int(i % f.width), y = int(i / f.width), samples = 0;
        float sum = 0;
        for (int v = std::max(0, y - 1); v <= std::min(y + 1, int(f.height) - 1); ++v)
            for (int u = std::max(0, x - 1); u <= std::min(x + 1, int(f.width) - 1); ++u) {
                size_t j = size_t(v) * f.width + u;
                if (f.object_id[i] == f.object_id[j]) {
                    sum += f.ao[j];
                    ++samples;
                }
            }
        ao = sum / samples;
    }
    return std::isfinite(ao) ? 1.f - std::clamp(ao, 0.f, 1.f) : 0.f;
}

} // namespace

void line(const SceneSnapshot& scene, const FrameBuffers& f, std::vector<uint8_t>& out) {
    if (f.depth.size() != size_t(f.width) * f.height) return;
    View view(f, scene.camera);
    for (const auto& [id, inst] : scene.instances) {
        if (!inst.visible) continue;
        auto layer = scene.layers.find(inst.layer_id);
        if (layer != scene.layers.end() && !layer->second.visible) continue;
        auto mesh = scene.meshes.find(inst.mesh_id);
        if (mesh != scene.meshes.end() && mesh->second) draw_mesh(view, *mesh->second, inst);
    }
    // Composite only once at shared edges and intersections.
    constexpr int color[3] = {30, 38, 45};
    for (size_t i = 0; i < view.ink.size(); ++i) {
        int ink = view.ink[i];
        uint8_t* p = out.data() + i * 4;
        if (!std::isfinite(f.depth[i])) {
            p[0] = p[1] = p[2] = p[3];
        } else if (f.ao.size() == view.ink.size()) {
            float shadow = 1.f - (0.12f + 0.16f * std::min(1.f, f.samples / 8.f)) * contact(f, i);
            for (int k = 0; k < 3; ++k)
                p[k] = uint8_t(p[k] * shadow + 0.5f);
        }
        if (!ink) continue;
        for (int k = 0; k < 3; ++k)
            p[k] = uint8_t((p[k] * (255 - ink) + color[k] * ink + 127) / 255);
        p[3] = uint8_t(ink + (p[3] * (255 - ink) + 127) / 255);
    }
}

void clay(const FrameBuffers& f, std::vector<uint8_t>& out) {
    size_t count = size_t(f.width) * f.height;
    if (f.ao.size() != count || f.depth.size() != count) return;
    for (size_t i = 0; i < count; ++i) {
        uint8_t* p = out.data() + i * 4;
        // A broad studio fill separates faces under a nearly uniform sky.
        float fill = 0;
        if (f.normal.size() == 4 * count) {
            auto n = f.normal.data() + 4 * i;
            fill = std::clamp(-0.54f * n[0] - 0.24f * n[1] + 0.8f * n[2], -1.f, 1.f);
        }
        float strength = 0.32f * std::min(1.f, f.samples / 8.f);
        float luma = 0.2126f * p[0] + 0.7152f * p[1] + 0.0722f * p[2];
        float plaster = 0.65f * luma + (0.35f + 0.18f * fill) * p[3];
        float value = std::isfinite(f.depth[i]) ? std::min(0.95f * p[3], plaster) * (1 - strength * contact(f, i))
                                                : 0.985f * p[3];
        p[0] = uint8_t(value + 0.5f);
        p[1] = uint8_t(value * 0.992f + 0.5f);
        p[2] = uint8_t(value * 0.972f + 0.5f);
    }
}

void paper(const FrameBuffers& f, std::vector<uint8_t>& out) {
    static constexpr uint8_t height[] = {
#include "paper_data.inc"
    };
    static_assert(sizeof(height) == 1024 * 600);
    clay(f, out);
    // Two offset, differently oriented samples break up repetition on large sheets.
    // Anchor grain to the image rather than the sample number during refinement.
    for (uint32_t y = 0; y < f.height; ++y) {
        float v = (y + 0.5f) / f.height;
        for (uint32_t x = 0; x < f.width; ++x) {
            size_t i = size_t(y) * f.width + x;
            uint8_t* p = out.data() + 4 * i;
            if (!p[3]) continue;
            float fibre = (height[(y % 600) * 1024 + x % 1024] - 152.f) * 0.19f +
                          (height[((x + 113) % 600) * 1024 + (y + 307) % 1024] - 152.f) * 0.09f;
            float a = p[3] / 255.f;
            float tone = p[0] / a;
            float wash = std::isfinite(f.depth[i]) ? 0.f : std::max(0.f, 1.f - 1.45f * v);
            // Warm rag paper, with a blue-grey wash grading into the horizon.
            float base = tone * 0.94f + 6.f + fibre;
            float rgb[] = {base + 7.f - 49.f * wash, base - 3.f - 22.f * wash,
                           base - 21.f + 2.f * wash};
            for (int k = 0; k < 3; ++k) p[k] = uint8_t(a * std::clamp(rgb[k], 0.f, 255.f) + 0.5f);
        }
    }
}

void muted(std::vector<uint8_t>& out) {
    for (size_t i = 0; i < out.size(); i += 4) {
        auto* p = out.data() + i;
        const float grey = 0.2126f * p[0] + 0.7152f * p[1] + 0.0722f * p[2];
        for (int k = 0; k < 3; ++k) {
            const float tone = 0.48f * p[k] + 0.52f * grey;
            p[k] = uint8_t(0.84f * tone + 0.115f * p[3] + 0.5f);
        }
    }
}

} // namespace rs::diagram
