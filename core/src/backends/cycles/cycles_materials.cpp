// Material graphs for the Cycles backend. Only Cycles (Apache-2.0) APIs are used.
//
// Every material becomes one Principled BSDF. Scalars set the node's inputs
// directly; a texture adds an Image Texture node whose colour (colour slots)
// or luminance / alpha (value slots) is blended over the scalar by its amount.
// Bump and normal maps feed the BSDF's Normal input, a displacement map the
// output's Displacement socket. Identical image lookups (same file, mapping
// and sampling) share one node, e.g. a base colour texture whose alpha also
// cuts out the surface.
#include "cycles_materials.h"

// shader.h must come before the other scene headers (see cycles_backend.cpp).
#include "scene/shader.h"
#include "scene/shader_graph.h"
#include "scene/shader_nodes.h"
#include "util/colorspace.h"

#include <algorithm>
#include <cctype>
#include <cstring>
#include <filesystem>
#include <map>
#include <string>
#include <system_error>
#include <unordered_map>
#include <vector>

namespace rs::cycles {
namespace {

ccl::float3 f3(const std::array<float, 3>& a) { return ccl::make_float3(a[0], a[1], a[2]); }

bool is_colour_slot(uint32_t slot) {
    return slot == RS_TEX_BASE_COLOR || slot == RS_TEX_EMISSION || slot == RS_TEX_SUBSURFACE_COLOR;
}

bool ends_with_ci(const std::string& s, const char* suffix) {
    const size_t n = std::strlen(suffix);
    if (s.size() < n) return false;
    for (size_t i = 0; i < n; ++i)
        if (std::tolower(static_cast<unsigned char>(s[s.size() - n + i])) != suffix[i]) return false;
    return true;
}

// Colour images: sRGB unless flagged linear or a float format. Deterministic,
// independent of the OCIO config's default roles.
ccl::ustring colour_space_for(const Texture& t) {
    if (!is_colour_slot(t.slot)) return ccl::u_colorspace_data;
    if ((t.flags & RS_TEXF_LINEAR) || ends_with_ci(t.path, ".exr") || ends_with_ci(t.path, ".hdr"))
        return ccl::u_colorspace_scene_linear;
    return ccl::u_colorspace_srgb;
}

bool is_identity(const std::array<float, 12>& m) {
    static constexpr std::array<float, 12> id{1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1, 0};
    return m == id;
}

// A value is either a constant or a node output.
struct Value {
    float constant = 0;
    ccl::ShaderOutput* out = nullptr;
};
struct Colour {
    ccl::float3 constant = ccl::zero_float3();
    ccl::ShaderOutput* out = nullptr;
};

class Builder {
public:
    explicit Builder(ccl::ShaderGraph* g) : g_(g) {}

    struct Sample {
        ccl::ShaderOutput* colour = nullptr;
        ccl::ShaderOutput* alpha = nullptr;
    };

    // Image lookup for a texture, shared between textures with the same file,
    // mapping and sampling.
    Sample sample(const Texture& t) {
        const ccl::ustring cs = colour_space_for(t);
        std::string key = t.path;
        key += '\x1f';
        key += cs.string();
        key += '\x1f';
        key += std::to_string(t.projection) + ',' + std::to_string(t.flags & (RS_TEXF_CLAMP | RS_TEXF_CLOSEST)) + ',' +
               std::to_string(t.box_blend);
        for (float v : t.transform) key += ',' + std::to_string(v);
        if (auto it = samples_.find(key); it != samples_.end()) return it->second;

        auto* img = g_->create_node<ccl::ImageTextureNode>();
        img->set_filename(ccl::ustring(t.path));
        img->set_colorspace(cs);
        img->set_extension((t.flags & RS_TEXF_CLAMP) ? ccl::EXTENSION_CLIP : ccl::EXTENSION_REPEAT);
        img->set_interpolation((t.flags & RS_TEXF_CLOSEST) ? ccl::INTERPOLATION_CLOSEST : ccl::INTERPOLATION_LINEAR);
        if (t.projection == RS_TEXPROJ_WORLD_BOX) {
            img->set_projection(ccl::NODE_IMAGE_PROJ_BOX);
            img->set_projection_blend(t.box_blend);
        }
        if (ccl::ShaderOutput* v = vector_for(t)) g_->connect(v, img->input("Vector"));
        Sample s{img->output("Color"), img->output("Alpha")};
        samples_.emplace(std::move(key), s);
        return s;
    }

    // Scalar read from a texture: luminance or alpha, optionally inverted.
    ccl::ShaderOutput* scalar(const Texture& t) {
        const Sample s = sample(t);
        ccl::ShaderOutput* v = s.alpha;
        if (!(t.flags & RS_TEXF_ALPHA_CHANNEL)) {
            auto* bw = g_->create_node<ccl::RGBToBWNode>();
            g_->connect(s.colour, bw->input("Color"));
            v = bw->output("Val");
        }
        if (t.flags & RS_TEXF_INVERT) {
            auto* inv = math(ccl::NODE_MATH_SUBTRACT);
            inv->set_value1(1.0f);
            g_->connect(v, inv->input("Value2"));
            v = inv->output("Value");
        }
        return v;
    }

    // Blend weight of a texture: its amount, times the image alpha outside the
    // tile when clamped (so the material shows through around a decal).
    Value factor(const Texture& t) {
        const float amount = std::clamp(t.amount, 0.0f, 1.0f);
        if (!(t.flags & RS_TEXF_CLAMP)) return {amount, nullptr};
        auto* mul = math(ccl::NODE_MATH_MULTIPLY);
        g_->connect(sample(t).alpha, mul->input("Value1"));
        mul->set_value2(amount);
        return {0, mul->output("Value")};
    }

    // Blends every texture of `slot` over `base`, in order.
    Value blend_value(float base, const Material& m, uint32_t slot) {
        Value cur{base, nullptr};
        for (const Texture& t : m.textures) {
            if (t.slot != slot || !usable(t)) continue;
            ccl::ShaderOutput* tex = scalar(t);
            const Value f = factor(t);
            if (!f.out && f.constant >= 1.0f) {
                cur = {0, tex};
                continue;
            }
            if (!f.out && f.constant <= 0.0f) continue;
            // cur + (tex - cur) * f
            auto* diff = math(ccl::NODE_MATH_SUBTRACT);
            g_->connect(tex, diff->input("Value1"));
            set_or_link(diff->input("Value2"), cur);
            auto* mad = math(ccl::NODE_MATH_MULTIPLY_ADD);
            g_->connect(diff->output("Value"), mad->input("Value1"));
            set_or_link(mad->input("Value2"), f);
            set_or_link(mad->input("Value3"), cur);
            cur = {0, mad->output("Value")};
        }
        return cur;
    }

    Colour blend_colour(ccl::float3 base, const Material& m, uint32_t slot) {
        Colour cur{base, nullptr};
        for (const Texture& t : m.textures) {
            if (t.slot != slot || !usable(t)) continue;
            ccl::ShaderOutput* tex = sample(t).colour;
            const Value f = factor(t);
            if (!f.out && f.constant >= 1.0f) {
                cur = {ccl::zero_float3(), tex};
                continue;
            }
            if (!f.out && f.constant <= 0.0f) continue;
            cur = {ccl::zero_float3(), mix(f, cur, {ccl::zero_float3(), tex})};
        }
        return cur;
    }

    // mix(a, b, f) for colours.
    ccl::ShaderOutput* mix(const Value& f, const Colour& a, const Colour& b) {
        auto* mx = g_->create_node<ccl::MixColorNode>();
        mx->set_blend_type(ccl::NODE_MIX_BLEND);
        mx->set_use_clamp(false);
        set_or_link(mx->input("Factor"), f);
        set_or_link(mx->input("A"), a);
        set_or_link(mx->input("B"), b);
        return mx->output("Result");
    }

    // Tangent-space normal map, or a height map turned into a normal with the
    // bump node, chained onto `normal` (null = the shading normal).
    ccl::ShaderOutput* perturb(const Texture& t, bool as_normal_map, ccl::ShaderOutput* normal) {
        if (as_normal_map) {
            auto* nm = g_->create_node<ccl::NormalMapNode>();
            nm->set_space(ccl::NODE_NORMAL_MAP_TANGENT);
            nm->set_convention((t.flags & RS_TEXF_NORMAL_DIRECTX) ? int(ccl::NODE_NORMAL_MAP_CONVENTION_DIRECTX)
                                                                  : int(ccl::NODE_NORMAL_MAP_CONVENTION_OPENGL));
            nm->set_strength(std::max(0.0f, t.amount));
            g_->connect(sample(t).colour, nm->input("Color"));
            // A later bump map perturbs the normal-mapped normal (see below); a
            // normal map itself starts from the shading normal.
            return nm->output("Normal");
        }
        auto* bump = g_->create_node<ccl::BumpNode>();
        bump->input("Strength")->set(std::clamp(t.amount, 0.0f, 1.0f));
        bump->input("Distance")->set(kBumpDistance * std::max(1.0f, t.amount));
        g_->connect(scalar(t), bump->input("Height"));
        if (normal) g_->connect(normal, bump->input("Normal"));
        return bump->output("Normal");
    }

    static bool usable(const Texture& t) { return !t.path.empty() && file_exists_utf8(t.path); }

    void set_or_link(ccl::ShaderInput* in, const Value& v) {
        if (v.out) g_->connect(v.out, in);
        else in->set(v.constant);
    }
    void set_or_link(ccl::ShaderInput* in, const Colour& c) {
        if (c.out) g_->connect(c.out, in);
        else in->set(c.constant);
    }

private:
    ccl::MathNode* math(ccl::NodeMathType type) {
        auto* n = g_->create_node<ccl::MathNode>();
        n->set_math_type(type);
        n->set_use_clamp(false);
        return n;
    }

    // Texture-space coordinates: the mesh UV or the world position in metres,
    // through the texture's affine transform. Null = the image node's default
    // (the mesh UV map, untransformed).
    ccl::ShaderOutput* vector_for(const Texture& t) {
        const bool world = t.projection == RS_TEXPROJ_WORLD_PLANAR || t.projection == RS_TEXPROJ_WORLD_BOX;
        if (!world && is_identity(t.transform)) return nullptr;
        ccl::ShaderOutput* src;
        if (world) {
            if (!geometry_) geometry_ = g_->create_node<ccl::GeometryNode>();
            src = geometry_->output("Position");
        } else {
            if (!texcoord_) texcoord_ = g_->create_node<ccl::TextureCoordinateNode>();
            src = texcoord_->output("UV");
        }
        if (is_identity(t.transform)) return src;
        auto* xyz = g_->create_node<ccl::CombineXYZNode>();
        static const char* const kAxis[3] = {"X", "Y", "Z"};
        for (int r = 0; r < 3; ++r) {
            const float* row = t.transform.data() + r * 4;
            auto* dot = g_->create_node<ccl::VectorMathNode>();
            dot->set_math_type(ccl::NODE_VECTOR_MATH_DOT_PRODUCT);
            g_->connect(src, dot->input("Vector1"));
            dot->set_vector2(ccl::make_float3(row[0], row[1], row[2]));
            auto* add = math(ccl::NODE_MATH_ADD);
            g_->connect(dot->output("Value"), add->input("Value1"));
            add->set_value2(row[3]);
            g_->connect(add->output("Value"), xyz->input(kAxis[r]));
        }
        return xyz->output("Vector");
    }

    ccl::ShaderGraph* g_;
    ccl::GeometryNode* geometry_ = nullptr;
    ccl::TextureCoordinateNode* texcoord_ = nullptr;
    std::map<std::string, Sample> samples_;
};

bool has_texture(const Material& m, uint32_t slot) {
    return std::any_of(m.textures.begin(), m.textures.end(),
                       [&](const Texture& t) { return t.slot == slot && Builder::usable(t); });
}

// ---- daylight through screens and glazing (docs/lighting.md) ----------------
//
// Caustics are off, so Cycles lets no light through a glass closure: a shadow
// ray stops at it and a diffuse bounce ignores it. A room behind glazed or
// papered openings is then lit only through gaps in the model, which is dark
// and very noisy. Three small changes to the surface closure fix that without
// changing how a transmissive material looks to the camera:
//  - a matte sheet (paper, fabric: transmission with roughness >= kSheetRoughness)
//    scatters the transmitted light instead of passing it straight on, so it
//    glows from behind and cannot be seen through;
//  - a pane that does not refract (IOR 1, Rhino's default for a custom material)
//    is transparent to every ray but the camera's;
//  - any other transmissive material is transparent to shadow rays, tinted by
//    what it transmits (the usual architectural glass).
// A closed mesh is a slab with two faces. Light should cross it once, so the
// face it leaves through is fully transparent for the first two cases.
constexpr float kSheetRoughness = 0.75f;
constexpr float kNoRefractionIor = 1.01f;

ccl::ShaderOutput* daylight_through(ccl::ShaderGraph* g, Builder& b, ccl::PrincipledBsdfNode* p, const Material& m,
                                    const Colour& base, bool open_mesh) {
    ccl::ShaderOutput* surface = p->output("BSDF");
    const bool textured = has_texture(m, RS_TEX_TRANSMISSION) || has_texture(m, RS_TEX_ROUGHNESS);
    const float t = std::clamp(m.transmission, 0.0f, 1.0f);
    if (!(t > 0.0f) && !has_texture(m, RS_TEX_TRANSMISSION)) return surface;

    auto mix_closure = [&](ccl::ShaderOutput* fac, ccl::ShaderOutput* a, ccl::ShaderOutput* c) {
        auto* mx = g->create_node<ccl::MixClosureNode>();
        g->connect(fac, mx->input("Fac"));
        g->connect(a, mx->input("Closure1"));
        g->connect(c, mx->input("Closure2"));
        return mx->output("Closure");
    };
    const bool slab = !open_mesh && !m.thin_walled; // the closed-mesh variant of the shader
    const bool sheet = !textured && m.roughness >= kSheetRoughness;
    const bool no_refraction = !textured && (m.ior > 0 ? m.ior : 1.5f) <= kNoRefractionIor;
    if (sheet || no_refraction) {
        p->set_thin_wall(1);
        if (sheet) {
            // Thin-walled subsurface is a diffuse and a translucent lobe (OpenPBR);
            // the anisotropy sets their shares: 1 - t reflected, t transmitted.
            p->input("Transmission Weight")->set(0.0f);
            p->input("Subsurface Weight")->set(1.0f);
            p->input("Subsurface Anisotropy")->set(2.0f * t - 1.0f);
        }
        if (slab) {
            auto* geo = g->create_node<ccl::GeometryNode>();
            auto* clear = g->create_node<ccl::TransparentBsdfNode>();
            clear->set_color(ccl::make_float3(1, 1, 1));
            surface = mix_closure(geo->output("Backfacing"), surface, clear->output("BSDF"));
        }
        return surface; // a thin pane with no refraction is already transparent to shadow rays
    }
    // Shadow rays: what the material transmits, uncoloured where it is cut out.
    const float a = has_texture(m, RS_TEX_ALPHA) ? 1.0f : std::clamp(m.alpha, 0.0f, 1.0f);
    auto* through = g->create_node<ccl::TransparentBsdfNode>();
    if (base.out || has_texture(m, RS_TEX_TRANSMISSION)) {
        const Colour black{ccl::zero_float3(), nullptr};
        g->connect(b.mix(b.blend_value(t, m, RS_TEX_TRANSMISSION), black, base), through->input("Color"));
    } else {
        through->set_color(base.constant * (t * a) + ccl::make_float3(1, 1, 1) * (1.0f - a));
    }
    auto* path = g->create_node<ccl::LightPathNode>();
    return mix_closure(path->output("Is Shadow Ray"), surface, through->output("BSDF"));
}

} // namespace

bool file_exists_utf8(const std::string& path) {
    if (path.empty()) return false;
    std::error_code ec;
    const std::filesystem::path p(std::u8string(reinterpret_cast<const char8_t*>(path.data()), path.size()));
    return std::filesystem::is_regular_file(p, ec);
}

bool has_displacement(const Material& m) {
    return m.displacement_scale != 0.0f && has_texture(m, RS_TEX_DISPLACEMENT);
}

bool wants_thin_variant(const Material& m) {
    return !m.thin_walled && m.transmission > 0.0f;
}

std::unique_ptr<ccl::ShaderGraph> build_material_graph(const Material& m, const GraphOptions& opt) {
    auto g = std::make_unique<ccl::ShaderGraph>();
    Builder b(g.get());
    auto* p = g->create_node<ccl::PrincipledBsdfNode>();

    // Base colour, mixed towards the subsurface colour by the subsurface weight
    // (the scattering albedo of a Disney-style material, as Blender converts it).
    Colour base = b.blend_colour(f3(m.base_color), m, RS_TEX_BASE_COLOR);
    const Value sss = b.blend_value(std::clamp(m.subsurface, 0.0f, 1.0f), m, RS_TEX_SUBSURFACE);
    const bool sss_on = sss.out || sss.constant > 0.0f;
    if (sss_on) {
        const bool own_colour = m.subsurface_color != std::array<float, 3>{0, 0, 0} ||
                                has_texture(m, RS_TEX_SUBSURFACE_COLOR);
        if (own_colour) {
            const ccl::float3 sc = m.subsurface_color != std::array<float, 3>{0, 0, 0} ? f3(m.subsurface_color)
                                                                                       : f3(m.base_color);
            const Colour sss_colour = b.blend_colour(sc, m, RS_TEX_SUBSURFACE_COLOR);
            if (!sss.out && !base.out && !sss_colour.out)
                base.constant = base.constant + (sss_colour.constant - base.constant) * sss.constant;
            else
                base = {ccl::zero_float3(), b.mix(sss, base, sss_colour)};
        }
        b.set_or_link(p->input("Subsurface Weight"), sss);
        p->set_subsurface_radius(ccl::make_float3(1.0f, 1.0f, 1.0f));
        p->set_subsurface_scale(std::max(m.subsurface_radius, 1e-5f));
    }
    b.set_or_link(p->input("Base Color"), base);

    b.set_or_link(p->input("Metallic"), b.blend_value(std::clamp(m.metallic, 0.0f, 1.0f), m, RS_TEX_METALLIC));
    b.set_or_link(p->input("Roughness"), b.blend_value(std::clamp(m.roughness, 0.0f, 1.0f), m, RS_TEX_ROUGHNESS));
    // 0.5 = the IOR's own reflectance; Disney "specular" maps 1:1 (1 doubles F0).
    b.set_or_link(p->input("Specular IOR Level"),
                  b.blend_value(std::clamp(m.specular, 0.0f, 1.0f), m, RS_TEX_SPECULAR));
    // Rhino writes IOR 1 for a material that never set one. On an opaque
    // material that would mean no surface reflection at all (F0 = 0): no sheen
    // on tiles, timber or stone. It gets the default dielectric instead; a
    // transmissive material keeps its IOR (see daylight_through).
    const float ior = m.ior > 0 ? m.ior : 1.5f;
    const bool opaque = !(m.transmission > 0.0f) && !has_texture(m, RS_TEX_TRANSMISSION);
    p->set_ior(opaque && ior <= kNoRefractionIor ? 1.5f : ior);
    b.set_or_link(p->input("Transmission Weight"),
                  b.blend_value(std::clamp(m.transmission, 0.0f, 1.0f), m, RS_TEX_TRANSMISSION));
    b.set_or_link(p->input("Alpha"), b.blend_value(std::clamp(m.alpha, 0.0f, 1.0f), m, RS_TEX_ALPHA));
    p->set_thin_wall((m.thin_walled || opt.force_thin_walled) ? 1 : 0);

    // Tints: white .. base colour.
    const Colour white{ccl::make_float3(1, 1, 1), nullptr};
    auto tint = [&](float amount, uint32_t slot, const char* input) {
        const Value t = b.blend_value(std::clamp(amount, 0.0f, 1.0f), m, slot);
        if (!t.out && t.constant <= 0.0f) return; // socket default is white
        if (!t.out && !base.out) {
            p->input(input)->set(white.constant + (base.constant - white.constant) * t.constant);
            return;
        }
        g->connect(b.mix(t, white, base), p->input(input));
    };
    tint(m.specular_tint, RS_TEX_SPECULAR_TINT, "Specular Tint");

    b.set_or_link(p->input("Anisotropic"), b.blend_value(std::clamp(m.anisotropic, 0.0f, 1.0f), m, RS_TEX_ANISOTROPIC));
    b.set_or_link(p->input("Anisotropic Rotation"), b.blend_value(m.anisotropic_rotation, m, RS_TEX_ANISOTROPIC_ROTATION));

    const Value sheen = b.blend_value(std::clamp(m.sheen, 0.0f, 1.0f), m, RS_TEX_SHEEN);
    b.set_or_link(p->input("Sheen Weight"), sheen);
    if (sheen.out || sheen.constant > 0.0f) tint(m.sheen_tint, RS_TEX_SHEEN_TINT, "Sheen Tint");

    // Lacquer: physical IOR 1.5 coat (Disney's quarter-strength clearcoat is not reproduced).
    b.set_or_link(p->input("Coat Weight"), b.blend_value(std::clamp(m.clearcoat, 0.0f, 1.0f), m, RS_TEX_CLEARCOAT));
    b.set_or_link(p->input("Coat Roughness"),
                  b.blend_value(std::clamp(m.clearcoat_roughness, 0.0f, 1.0f), m, RS_TEX_CLEARCOAT_ROUGHNESS));

    const Colour emission = b.blend_colour(f3(m.emission_color), m, RS_TEX_EMISSION);
    b.set_or_link(p->input("Emission Color"), emission);
    p->set_emission_strength(std::max(0.0f, m.emission_strength));

    // Shading normal: normal maps first, then height (bump) maps on top.
    ccl::ShaderOutput* normal = nullptr;
    ccl::ShaderOutput* coat_normal = nullptr;
    for (const Texture& t : m.textures) {
        if (!Builder::usable(t)) continue;
        if (t.slot == RS_TEX_NORMAL || (t.slot == RS_TEX_BUMP && (t.flags & RS_TEXF_NORMAL_MAP)))
            normal = b.perturb(t, true, nullptr);
    }
    for (const Texture& t : m.textures) {
        if (!Builder::usable(t)) continue;
        if (t.slot == RS_TEX_BUMP && !(t.flags & RS_TEXF_NORMAL_MAP)) normal = b.perturb(t, false, normal);
        if (t.slot == RS_TEX_CLEARCOAT_BUMP)
            coat_normal = b.perturb(t, (t.flags & RS_TEXF_NORMAL_MAP) != 0, coat_normal);
    }
    if (normal) g->connect(normal, p->input("Normal"));
    if (coat_normal) g->connect(coat_normal, p->input("Coat Normal"));

    g->connect(daylight_through(g.get(), b, p, m, base, opt.force_thin_walled), g->output()->input("Surface"));

    // Displacement in world units (metres), along the normal.
    if (has_displacement(m)) {
        const Value h = b.blend_value(0.0f, m, RS_TEX_DISPLACEMENT);
        auto* disp = g->create_node<ccl::DisplacementNode>();
        disp->set_space(ccl::NODE_NORMAL_MAP_WORLD);
        disp->set_midlevel(m.displacement_midlevel);
        disp->set_scale(m.displacement_scale);
        b.set_or_link(disp->input("Height"), h);
        g->connect(disp->output("Displacement"), g->output()->input("Displacement"));
    }

    if (opt.albedo_aov) {
        auto* aov = g->create_node<ccl::OutputAOVNode>();
        aov->set_name(ccl::ustring(opt.albedo_aov));
        b.set_or_link(aov->input("Color"), base);
    }
    return g;
}

bool mesh_is_closed(const Mesh& m) {
    const size_t nv = m.positions.size() / 3, nt = m.indices.size() / 3;
    if (nt == 0) return false;
    // Weld identical positions (-0 and +0 are the same point).
    struct Key {
        uint32_t x, y, z;
        bool operator==(const Key&) const = default;
    };
    struct KeyHash {
        size_t operator()(const Key& k) const {
            uint64_t h = k.x * 0x9E3779B97F4A7C15ull;
            h ^= (k.y + 0x7F4A7C15ull + (h << 6) + (h >> 2)) * 0xBF58476D1CE4E5B9ull;
            h ^= (k.z + 0x94D049BB133111EBull + (h << 6) + (h >> 2));
            return size_t(h);
        }
    };
    auto bits = [](float f) {
        f += 0.0f;
        uint32_t u;
        std::memcpy(&u, &f, sizeof u);
        return u;
    };
    std::unordered_map<Key, uint32_t, KeyHash> weld;
    weld.reserve(nv);
    std::vector<uint32_t> canon(nv);
    for (size_t i = 0; i < nv; ++i) {
        const Key k{bits(m.positions[i * 3]), bits(m.positions[i * 3 + 1]), bits(m.positions[i * 3 + 2])};
        canon[i] = weld.try_emplace(k, uint32_t(weld.size())).first->second;
    }
    std::unordered_map<uint64_t, uint32_t> edges;
    edges.reserve(nt * 3);
    for (size_t t = 0; t < nt; ++t) {
        uint32_t v[3];
        for (int c = 0; c < 3; ++c) {
            const uint32_t idx = m.indices[t * 3 + c];
            if (idx >= nv) return false;
            v[c] = canon[idx];
        }
        for (int e = 0; e < 3; ++e) {
            uint32_t a = v[e], b = v[(e + 1) % 3];
            if (a == b) continue; // degenerate
            if (a > b) std::swap(a, b);
            ++edges[(uint64_t(a) << 32) | b];
        }
    }
    if (edges.empty()) return false;
    for (const auto& [k, n] : edges)
        if (n % 2 != 0) return false;
    return true;
}

} // namespace rs::cycles
