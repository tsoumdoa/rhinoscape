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
#include "key_light.h"

// shader.h must come before the other scene headers (see cycles_backend.cpp).
#include "scene/shader.h"
#include "scene/shader_graph.h"
#include "scene/shader_nodes.h"
#include "util/colorspace.h"

#include <algorithm>
#include <cctype>
#include <cmath>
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
    // Soft edges: the bevel node rounds the normal-mapped normal (it adds its
    // own deflection to its Normal input); height maps then perturb the result.
    // The coat follows the rounded base unless it has its own bump.
    if (opt.bevel_radius > 0) {
        auto* bevel = g->create_node<ccl::BevelNode>();
        bevel->set_samples(kBevelSamples);
        bevel->input("Radius")->set(opt.bevel_radius);
        if (normal) g->connect(normal, bevel->input("Normal"));
        normal = bevel->output("Normal");
        coat_normal = normal;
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

// ---- API 0.7 render modes ---------------------------------------------------

bool keeps_own_shader(const Material& m) {
    return m.transmission > 0.0f || m.alpha < 1.0f || (m.emission_strength > 0.0f && m.emission_color != std::array<float, 3>{0, 0, 0}) ||
           has_texture(m, RS_TEX_ALPHA) || has_texture(m, RS_TEX_TRANSMISSION) ||
           (m.emission_strength > 0.0f && has_texture(m, RS_TEX_EMISSION));
}

bool glass_like(const Material& m) { return m.transmission >= 0.4f; }

namespace {

// Small graph helpers for the mode graphs.
struct ModeBuilder {
    ccl::ShaderGraph* g;
    Builder& b;

    ccl::MathNode* math(ccl::NodeMathType type, bool clamp = false) {
        auto* n = g->create_node<ccl::MathNode>();
        n->set_math_type(type);
        n->set_use_clamp(clamp);
        return n;
    }
    // Colour times a scalar (either may be constant).
    Colour scale(const Colour& c, const Value& v) {
        if (!c.out && !v.out) return {c.constant * v.constant, nullptr};
        auto* vm = g->create_node<ccl::VectorMathNode>();
        vm->set_math_type(ccl::NODE_VECTOR_MATH_SCALE);
        b.set_or_link(vm->input("Vector1"), c);
        b.set_or_link(vm->input("Scale"), v);
        return {ccl::zero_float3(), vm->output("Vector")};
    }
    // Colour times a constant per-channel factor.
    Colour tint(const Colour& c, const std::array<float, 3>& f) {
        const ccl::float3 k = ccl::make_float3(f[0], f[1], f[2]);
        if (!c.out) return {c.constant * k, nullptr};
        auto* vm = g->create_node<ccl::VectorMathNode>();
        vm->set_math_type(ccl::NODE_VECTOR_MATH_MULTIPLY);
        b.set_or_link(vm->input("Vector1"), c);
        vm->set_vector2(k);
        return {ccl::zero_float3(), vm->output("Vector")};
    }
    Colour lerp_white(const Colour& c, float t) { // c + (1 - c) * t
        const Colour white{ccl::make_float3(1, 1, 1), nullptr};
        if (!c.out) return {c.constant + (white.constant - c.constant) * t, nullptr};
        return {ccl::zero_float3(), b.mix({t, nullptr}, c, white)};
    }
    // `c` laid over the clay colour at `amount`, blended in display values like
    // a layer's opacity (fade_over_clay, backend.h); constants fold here.
    Colour fade_over(const Colour& c, const std::array<float, 3>& clay, float amount) {
        if (amount >= 1.0f) return c;
        if (!c.out)
            return {ccl::make_float3(fade_over_clay(clay[0], c.constant.x, amount),
                                     fade_over_clay(clay[1], c.constant.y, amount),
                                     fade_over_clay(clay[2], c.constant.z, amount)),
                    nullptr};
        auto gamma = [&](ccl::ShaderOutput* in, float exponent) {
            auto* n = g->create_node<ccl::GammaNode>(); // pow per channel, for channels > 0
            g->connect(in, n->input("Color"));
            n->set_gamma(exponent);
            return n->output("Color");
        };
        auto encode = [](float x) { return std::pow(std::max(x, 0.0f), 1.0f / kColorAmountGamma); };
        const Colour clay_display{ccl::make_float3(encode(clay[0]), encode(clay[1]), encode(clay[2])), nullptr};
        const Colour colour_display{ccl::zero_float3(), gamma(c.out, 1.0f / kColorAmountGamma)};
        return {ccl::zero_float3(), gamma(b.mix({amount, nullptr}, clay_display, colour_display), kColorAmountGamma)};
    }
    ccl::ShaderOutput* emission(const Colour& c) {
        auto* em = g->create_node<ccl::EmissionNode>();
        em->set_strength(1.0f);
        b.set_or_link(em->input("Color"), c);
        return em->output("Emission");
    }
    ccl::ShaderOutput* transparent(const Value& v) {
        auto* tr = g->create_node<ccl::TransparentBsdfNode>();
        if (v.out) g->connect(v.out, tr->input("Color"));
        else tr->set_color(ccl::make_float3(v.constant, v.constant, v.constant));
        return tr->output("BSDF");
    }
    ccl::ShaderOutput* add(ccl::ShaderOutput* a, ccl::ShaderOutput* c) {
        if (!a) return c;
        if (!c) return a;
        auto* n = g->create_node<ccl::AddClosureNode>();
        g->connect(a, n->input("Closure1"));
        g->connect(c, n->input("Closure2"));
        return n->output("Closure");
    }
    // a * (1 - f) + c * f; constant f of 0 or 1 skips the mix.
    ccl::ShaderOutput* mix(ccl::ShaderOutput* a, ccl::ShaderOutput* c, const Value& f) {
        if (!f.out && f.constant <= 0.0f) return a;
        if (!f.out && f.constant >= 1.0f) return c;
        auto* n = g->create_node<ccl::MixClosureNode>();
        b.set_or_link(n->input("Fac"), f);
        g->connect(a, n->input("Closure1"));
        g->connect(c, n->input("Closure2"));
        return n->output("Closure");
    }
    // Hue and saturation of `c` at full brightness (x-ray glow tints).
    Colour bright_hue(const Colour& c) {
        auto* sep = g->create_node<ccl::SeparateColorNode>();
        sep->set_color_type(ccl::NODE_COMBSEP_COLOR_HSV);
        b.set_or_link(sep->input("Color"), c);
        auto* sat = math(ccl::NODE_MATH_MULTIPLY, true);
        g->connect(sep->output("Green"), sat->input("Value1"));
        sat->set_value2(0.8f);
        auto* comb = g->create_node<ccl::CombineColorNode>();
        comb->set_color_type(ccl::NODE_COMBSEP_COLOR_HSV);
        g->connect(sep->output("Red"), comb->input("Red"));
        g->connect(sat->output("Value"), comb->input("Green"));
        comb->set_b(1.0f);
        return {ccl::zero_float3(), comb->output("Color")};
    }
    // The see-through tint of a resin colour (resin_tint, backend.h); constants fold here.
    Colour resin_tint_of(const Colour& c, float global) {
        if (!c.out) {
            const auto t = resin_tint({c.constant.x, c.constant.y, c.constant.z}, global);
            return {ccl::make_float3(t[0], t[1], t[2]), nullptr};
        }
        // A textured or layer colour: the same formula from nodes.
        // v = max channel; hue = (c + eps) / (v + eps); tint = hue^power x dark(v).
        // As resin_tint: negative channels count as 0, and v is not limited to
        // 1 for the hue (a texel above 1 keeps its hue), only for the darkening.
        auto* pos = g->create_node<ccl::VectorMathNode>();
        pos->set_math_type(ccl::NODE_VECTOR_MATH_MAXIMUM);
        g->connect(c.out, pos->input("Vector1"));
        pos->set_vector2(ccl::zero_float3());
        auto* sep = g->create_node<ccl::SeparateColorNode>();
        sep->set_color_type(ccl::NODE_COMBSEP_COLOR_RGB);
        g->connect(pos->output("Vector"), sep->input("Color"));
        auto* rg = math(ccl::NODE_MATH_MAXIMUM);
        g->connect(sep->output("Red"), rg->input("Value1"));
        g->connect(sep->output("Green"), rg->input("Value2"));
        auto* value = math(ccl::NODE_MATH_MAXIMUM);
        g->connect(rg->output("Value"), value->input("Value1"));
        g->connect(sep->output("Blue"), value->input("Value2"));
        // 1 / (v + eps)
        auto* inv = math(ccl::NODE_MATH_DIVIDE);
        inv->set_value1(1.0f);
        auto* veps = math(ccl::NODE_MATH_ADD);
        g->connect(value->output("Value"), veps->input("Value1"));
        veps->set_value2(kResinTintEps);
        g->connect(veps->output("Value"), inv->input("Value2"));
        // (c + eps) / (v + eps), each channel in 0..1
        auto* lifted = g->create_node<ccl::VectorMathNode>();
        lifted->set_math_type(ccl::NODE_VECTOR_MATH_ADD);
        g->connect(pos->output("Vector"), lifted->input("Vector1"));
        lifted->set_vector2(ccl::make_float3(kResinTintEps, kResinTintEps, kResinTintEps));
        auto* hue = g->create_node<ccl::VectorMathNode>();
        hue->set_math_type(ccl::NODE_VECTOR_MATH_SCALE);
        g->connect(lifted->output("Vector"), hue->input("Vector1"));
        g->connect(inv->output("Value"), hue->input("Scale"));
        auto* low = g->create_node<ccl::VectorMathNode>();
        low->set_math_type(ccl::NODE_VECTOR_MATH_MAXIMUM);
        g->connect(hue->output("Vector"), low->input("Vector1"));
        low->set_vector2(ccl::make_float3(1e-4f, 1e-4f, 1e-4f)); // the gamma node needs channels > 0
        auto* high = g->create_node<ccl::VectorMathNode>();
        high->set_math_type(ccl::NODE_VECTOR_MATH_MINIMUM);
        g->connect(low->output("Vector"), high->input("Vector1"));
        high->set_vector2(ccl::make_float3(1, 1, 1));
        auto* pw = g->create_node<ccl::GammaNode>(); // pow per channel
        g->connect(high->output("Vector"), pw->input("Color"));
        pw->set_gamma(resin_tint_power(global));
        // dark = 1 - sqrt(global) x (kBase + kDark x (1 - v)) = a + b x v (resin_tint_dark)
        const float root = std::sqrt(std::clamp(global, 0.0f, 1.0f));
        auto* unit = math(ccl::NODE_MATH_MINIMUM); // v in 0..1 (it is never negative)
        g->connect(value->output("Value"), unit->input("Value1"));
        unit->set_value2(1.0f);
        auto* dark = math(ccl::NODE_MATH_MULTIPLY_ADD);
        g->connect(unit->output("Value"), dark->input("Value1"));
        dark->set_value2(kResinTintDark * root);
        dark->set_value3(1.0f - root * (kResinTintBase + kResinTintDark));
        return scale({ccl::zero_float3(), pw->output("Color")}, {0.0f, dark->output("Value")});
    }
};

// Resin shading (RS_MODE_RESIN, docs/modes.md): a model cast in tinted, frosted
// resin. Robust on open and intersecting meshes, so no refraction, volume or
// subsurface: a tinted see-through part and a matte plastic body (diffuse with
// some translucency, so back-lit parts glow), mixed by the opacity. The opacity
// is the global one lowered by the material's transmission and raised towards
// grazing angles, so silhouettes and rounded edges read denser. The surface is
// matte: there is no gloss coat. The see-through part is tinted like a pigment
// (resin_tint, backend.h), lighter at lower opacity, and frosted: what the
// camera sees through a surface is scattered about the view direction
// (kResinHaze), so it blurs more the further back it lies. Resin objects cast
// no shadows (the backend hides them from shadow rays): light soaks through a
// resin cast, and tracing tinted shadows through dozens of layers at every
// layer is what made the mode slow.
constexpr float kResinTranslucent = 0.3f; // share of the body that lets light through, diffusely

ccl::ShaderOutput* resin_surface(ModeBuilder& mb, const Material& m, VariantKind kind, const ModeGraphParams& p,
                                 const Colour& colour) {
    ccl::ShaderGraph* g = mb.g;
    Builder& b = mb.b;
    // Opacity: resin_density(global) x (1 - share x transmission) (resin_opacity);
    // glazing layers count as clear glass.
    const Value t = kind == VariantKind::Material
                        ? b.blend_value(std::clamp(m.transmission, 0.0f, 1.0f), m, RS_TEX_TRANSMISSION)
                        : Value{1.0f, nullptr};
    // Then per surface (resin_layer_opacity): 1 - sqrt(1 - opacity).
    const float global = std::clamp(p.resin_opacity, 0.0f, 1.0f);
    Value opacity{resin_layer_opacity(resin_opacity(global, t.constant)), nullptr};
    if (t.out) {
        // 1 - opacity = 1 - density + share x density x t, with t in 0..1 as
        // resin_opacity takes it (a texel above 1 is clear glass, no clearer).
        const float density = resin_density(global);
        auto* unit = mb.math(ccl::NODE_MATH_MAXIMUM, true);
        g->connect(t.out, unit->input("Value1"));
        unit->set_value2(0.0f);
        auto* clear = mb.math(ccl::NODE_MATH_MULTIPLY_ADD, true);
        g->connect(unit->output("Value"), clear->input("Value1"));
        clear->set_value2(kResinTransmissionShare * density);
        clear->set_value3(1.0f - density);
        auto* root = mb.math(ccl::NODE_MATH_SQRT, true);
        g->connect(clear->output("Value"), root->input("Value1"));
        auto* layer = mb.math(ccl::NODE_MATH_SUBTRACT, true);
        layer->set_value1(1.0f);
        g->connect(root->output("Value"), layer->input("Value2"));
        opacity = {0.0f, layer->output("Value")};
    }
    // Soft edges round every lobe and the facing term.
    ccl::ShaderOutput* normal = nullptr;
    if (p.bevel_radius > 0) {
        auto* bevel = g->create_node<ccl::BevelNode>();
        bevel->set_samples(kBevelSamples);
        bevel->input("Radius")->set(p.bevel_radius);
        normal = bevel->output("Normal");
    }
    auto shade_normal = [&](ccl::ShaderNode* n) {
        if (normal) g->connect(normal, n->input("Normal"));
    };
    // Facing: 1 - |cos|, the same on both sides of a surface.
    auto* lw = g->create_node<ccl::LayerWeightNode>();
    lw->input("Blend")->set(0.5f);
    shade_normal(lw);
    auto* edge = mb.math(ccl::NODE_MATH_POWER, true);
    g->connect(lw->output("Facing"), edge->input("Value1"));
    edge->set_value2(kResinEdgePower);
    // opacity + (1 - opacity) x kResinEdge x facing^power (resin_edge_opacity)
    auto* dense = mb.math(ccl::NODE_MATH_MULTIPLY_ADD, true);
    g->connect(edge->output("Value"), dense->input("Value1"));
    if (!opacity.out) {
        dense->set_value2(kResinEdge * (1.0f - opacity.constant));
        dense->set_value3(opacity.constant);
    } else {
        auto* rest = mb.math(ccl::NODE_MATH_MULTIPLY_ADD);
        g->connect(opacity.out, rest->input("Value1"));
        rest->set_value2(-kResinEdge);
        rest->set_value3(kResinEdge);
        g->connect(rest->output("Value"), dense->input("Value2"));
        g->connect(opacity.out, dense->input("Value3"));
    }
    // The solid part: matte coloured plastic that glows where light comes from behind.
    auto* diffuse = g->create_node<ccl::DiffuseBsdfNode>();
    b.set_or_link(diffuse->input("Color"), colour);
    shade_normal(diffuse);
    auto* glow = g->create_node<ccl::TranslucentBsdfNode>();
    b.set_or_link(glow->input("Color"), colour);
    shade_normal(glow);
    ccl::ShaderOutput* body = mb.mix(diffuse->output("BSDF"), glow->output("BSDF"), {kResinTranslucent, nullptr});
    // The see-through part, tinted. The pigment follows the material's own
    // transmission (a transmission texture changes the opacity only).
    const float pigment = resin_pigment(global, kind == VariantKind::Material ? m.transmission : 1.0f);
    const Colour tint = mb.resin_tint_of(colour, pigment);
    auto* straight = g->create_node<ccl::TransparentBsdfNode>();
    b.set_or_link(straight->input("Color"), tint);
    // Frost: the camera's ray goes on in a direction scattered about its own,
    // so what lies behind blurs more the further back it is. A ray portal that
    // keeps the position does that and still counts as a transparent layer
    // (alpha, the transmit pass and the bounce budget stay as they are). The
    // scatter is white noise of the hit position, which differs per sample;
    // two of them add up to a tent in -kResinHaze..kResinHaze per axis.
    auto* geo = g->create_node<ccl::GeometryNode>();
    auto noise = [&](float w) {
        auto* n = g->create_node<ccl::WhiteNoiseTextureNode>();
        n->set_dimensions(4);
        g->connect(geo->output("Position"), n->input("Vector"));
        n->set_w(w);
        return n->output("Color");
    };
    auto vmath = [&](ccl::NodeVectorMathType type, ccl::ShaderOutput* a, ccl::ShaderOutput* c) {
        auto* n = g->create_node<ccl::VectorMathNode>();
        n->set_math_type(type);
        g->connect(a, n->input("Vector1"));
        if (c) g->connect(c, n->input("Vector2"));
        return n;
    };
    auto* sum = vmath(ccl::NODE_VECTOR_MATH_ADD, noise(0.37f), noise(7.13f)); // 0..2 per axis
    auto* centred = vmath(ccl::NODE_VECTOR_MATH_SUBTRACT, sum->output("Vector"), nullptr);
    centred->set_vector2(ccl::make_float3(1, 1, 1));
    auto* spread = vmath(ccl::NODE_VECTOR_MATH_SCALE, centred->output("Vector"), nullptr);
    spread->set_scale(kResinHaze);
    // The ray's direction is -Incoming; the portal normalises the sum. An
    // offset that would turn a grazing ray back out of the surface is dropped
    // (as in the reference backend): that ray would skip the far side of this
    // shell and its tint. True Normal faces the side the ray came from.
    auto* scattered = vmath(ccl::NODE_VECTOR_MATH_SUBTRACT, spread->output("Vector"), geo->output("Incoming"));
    auto* side = vmath(ccl::NODE_VECTOR_MATH_DOT_PRODUCT, scattered->output("Vector"), geo->output("True Normal"));
    auto* through = mb.math(ccl::NODE_MATH_LESS_THAN);
    g->connect(side->output("Value"), through->input("Value1"));
    through->set_value2(0.0f);
    auto* kept = vmath(ccl::NODE_VECTOR_MATH_SCALE, spread->output("Vector"), nullptr);
    g->connect(through->output("Value"), kept->input("Scale"));
    auto* onward = vmath(ccl::NODE_VECTOR_MATH_SUBTRACT, kept->output("Vector"), geo->output("Incoming"));
    auto* frosted = g->create_node<ccl::RayPortalBsdfNode>();
    b.set_or_link(frosted->input("Color"), tint);
    g->connect(onward->output("Vector"), frosted->input("Direction"));
    // Only camera rays (also through earlier layers) are scattered. Light
    // passes straight through as before: once a shader holds a ray portal,
    // Cycles counts every light its later rays hit in full
    // (PATH_RAY_MIS_SKIP) on top of the direct light, which shows as white
    // specks from the sun. The mix weight is 0 or 1, so the portal is absent
    // from the shader for every other ray.
    auto* path = g->create_node<ccl::LightPathNode>();
    ccl::ShaderOutput* clear =
        mb.mix(straight->output("BSDF"), frosted->output("BSDF"), {0.0f, path->output("Is Camera Ray")});
    return mb.mix(clear, body, {0.0f, dense->output("Value")});
}

} // namespace

std::unique_ptr<ccl::ShaderGraph> build_mode_graph(const Material& m, VariantKind kind, const ModeGraphParams& p,
                                                   const char* albedo_aov) {
    auto g = std::make_unique<ccl::ShaderGraph>();
    Builder b(g.get());
    ModeBuilder mb{g.get(), b};
    const bool ground = kind == VariantKind::Ground;
    const Colour white{ccl::make_float3(1, 1, 1), nullptr};

    // Surface colour.
    Colour colour;
    if (ground) {
        colour = {f3(p.ground), nullptr};
    } else if (p.surface == RS_SURFACE_CLAY) {
        colour = {f3(p.clay), nullptr};
    } else if (p.surface == RS_SURFACE_LAYER) {
        auto* info = g->create_node<ccl::ObjectInfoNode>();
        colour = {ccl::zero_float3(), info->output("Color")};
    } else if (kind == VariantKind::Ghost) {
        colour = {f3(m.base_color), nullptr};
    } else {
        colour = b.blend_colour(f3(m.base_color), m, RS_TEX_BASE_COLOR);
    }
    // AO and Toon lay the material or layer colour over the clay colour
    // (color_amount); the ground, clay and ghosts keep theirs.
    if (!ground && kind != VariantKind::Ghost && p.surface != RS_SURFACE_CLAY &&
        (p.shading == ModeShading::Ao || p.shading == ModeShading::Toon))
        colour = mb.fade_over(colour, p.clay, p.color_amount);

    // Cut-outs (alpha, alpha textures) and glass. Photo overrides only see
    // opaque materials (keeps_own_shader() keeps the rest on their own shader).
    Value alpha{1.0f, nullptr}, glass{0.0f, nullptr};
    if (!ground && p.shading != ModeShading::PhotoOverride) {
        alpha = b.blend_value(std::clamp(m.alpha, 0.0f, 1.0f), m, RS_TEX_ALPHA);
        if (p.shading == ModeShading::Resin) {
            // Resin reads the transmission itself (see below).
        } else if (kind == VariantKind::Glass || kind == VariantKind::Ghost) {
            glass = {1.0f, nullptr};
        } else {
            const Value t = b.blend_value(std::clamp(m.transmission, 0.0f, 1.0f), m, RS_TEX_TRANSMISSION);
            // Clear glass from transmission 0.4 (glass_like); translucent paper and
            // frosted panels below 0.25 stay solid surfaces.
            if (!t.out) {
                glass = {std::clamp((t.constant - 0.25f) / 0.15f, 0.0f, 1.0f), nullptr};
            } else {
                auto* ramp = mb.math(ccl::NODE_MATH_MULTIPLY_ADD, true);
                g->connect(t.out, ramp->input("Value1"));
                ramp->set_value2(1.0f / 0.15f);
                ramp->set_value3(-0.25f / 0.15f);
                glass = {0.0f, ramp->output("Value")};
            }
        }
    }
    // Pane tint: the glass colour lifted towards white; pale blue for clay.
    const Colour tint = p.surface == RS_SURFACE_CLAY && kind != VariantKind::Ghost
                            ? Colour{ccl::make_float3(0.80f, 0.88f, 0.94f), nullptr}
                            : mb.lerp_white(colour, 0.5f);

    ccl::ShaderOutput* surface = nullptr;
    switch (p.shading) {
    case ModeShading::PhotoOverride: {
        auto* d = g->create_node<ccl::DiffuseBsdfNode>();
        d->set_roughness(0.0f);
        b.set_or_link(d->input("Color"), colour);
        if (p.bevel_radius > 0) {
            auto* bevel = g->create_node<ccl::BevelNode>();
            bevel->set_samples(kBevelSamples);
            bevel->input("Radius")->set(p.bevel_radius);
            g->connect(bevel->output("Normal"), d->input("Normal"));
        }
        surface = d->output("BSDF");
        break;
    }
    case ModeShading::Ao: {
        auto* ao = g->create_node<ccl::AmbientOcclusionNode>();
        ao->set_samples(std::max(1, p.ao_samples));
        ao->set_distance(p.ao_distance);
        auto* pw = mb.math(ccl::NODE_MATH_POWER, true);
        g->connect(ao->output("AO"), pw->input("Value1"));
        pw->set_value2(p.ao_strength);
        const Value occ{0.0f, pw->output("Value")};
        if (ground && p.ground_cutout) {
            // Transparent film: only the occlusion darkens what is behind.
            auto* inv = mb.math(ccl::NODE_MATH_SUBTRACT, true);
            inv->set_value1(1.0f);
            g->connect(occ.out, inv->input("Value2"));
            surface = mb.mix(mb.transparent({1.0f, nullptr}), mb.emission({ccl::zero_float3(), nullptr}),
                             {0.0f, inv->output("Value")});
            break;
        }
        // Unlit: emission only. The diffuse closure receives no light (no lamps,
        // no sun, no bounces, the background lights nothing) but gives the
        // denoiser meaningful albedo and normal guides; with emission alone
        // they are empty and OIDN smears the occlusion across edges.
        auto* guide = g->create_node<ccl::DiffuseBsdfNode>();
        b.set_or_link(guide->input("Color"), colour);
        ccl::ShaderOutput* opaque = mb.add(mb.emission(mb.scale(colour, occ)), guide->output("BSDF"));
        // Glass: mostly see-through with a faint tint, excluded from occlusion
        // (object visibility, see the backend).
        ccl::ShaderOutput* pane = mb.mix(mb.transparent({1.0f, nullptr}), mb.emission(tint), {0.15f, nullptr});
        surface = mb.mix(opaque, pane, glass);
        break;
    }
    case ModeShading::Toon: {
        // Flat fill at the darkest level plus one toon closure per lighter band.
        // A diffuse toon closure with smooth 0 lit by a sun of irradiance 1 adds
        // weight / (2 pi (1 - cos(angle))) inside its cone and nothing outside,
        // so each closure is one crisp, noise-free step; the sun's shadow ray
        // removes all steps at once (cast shadows).
        const uint32_t n = ground ? 2u : std::clamp(p.bands, 2u, 5u);
        std::array<float, 3> prev = toon::level(n, 0); // shade, slightly cool (key_light.h)
        ccl::ShaderOutput* toon = mb.emission(mb.tint(colour, prev));
        for (uint32_t k = 1; k < n; ++k) {
            const float t = ground ? 0.0f : toon::threshold(n, k);
            const float angle = std::acos(std::clamp(t, 0.0f, 1.0f));
            const float cone = 2.0f * 3.14159265f * (1.0f - std::cos(angle));
            const std::array<float, 3> lv = toon::level(n, k);
            const std::array<float, 3> w{(lv[0] - prev[0]) * cone, (lv[1] - prev[1]) * cone, (lv[2] - prev[2]) * cone};
            prev = lv;
            auto* tb = g->create_node<ccl::ToonBsdfNode>();
            tb->set_component(ccl::CLOSURE_BSDF_DIFFUSE_TOON_ID);
            tb->input("Size")->set(angle / (0.5f * 3.14159265f));
            tb->input("Smooth")->set(0.0f);
            b.set_or_link(tb->input("Color"), mb.tint(colour, w));
            toon = mb.add(toon, tb->output("BSDF"));
        }
        // Glass: a flat, light, partly see-through tint.
        ccl::ShaderOutput* pane = mb.mix(mb.transparent({1.0f, nullptr}), mb.emission(mb.lerp_white(tint, 0.3f)),
                                         {0.3f, nullptr});
        surface = mb.mix(toon, pane, glass);
        break;
    }
    case ModeShading::Xray: {
        // Facing: 0 where the surface faces the camera, 1 at grazing angles and
        // silhouettes. Shells glow there and stay nearly clear elsewhere, so
        // overlapping walls read as stacked outlines.
        const Colour glow_colour = p.surface == RS_SURFACE_CLAY ? Colour{f3(p.clay), nullptr} : mb.bright_hue(colour);
        auto* lw = g->create_node<ccl::LayerWeightNode>();
        lw->input("Blend")->set(0.5f);
        auto* f3n = mb.math(ccl::NODE_MATH_POWER, true);
        g->connect(lw->output("Facing"), f3n->input("Value1"));
        f3n->set_value2(6.0f);
        auto* glow = mb.math(ccl::NODE_MATH_MULTIPLY_ADD);
        g->connect(f3n->output("Value"), glow->input("Value1"));
        glow->set_value2(0.85f);
        glow->set_value3(0.014f);
        // Glass glows at half strength.
        ccl::ShaderOutput* glow_v = glow->output("Value");
        if (glass.out || glass.constant > 0.0f) {
            auto* half = mb.math(ccl::NODE_MATH_MULTIPLY_ADD);
            b.set_or_link(half->input("Value1"), glass);
            half->set_value2(-0.5f);
            half->set_value3(1.0f);
            auto* mul = mb.math(ccl::NODE_MATH_MULTIPLY);
            g->connect(glow_v, mul->input("Value1"));
            g->connect(half->output("Value"), mul->input("Value2"));
            glow_v = mul->output("Value");
        }
        auto* f2 = mb.math(ccl::NODE_MATH_POWER, true);
        g->connect(lw->output("Facing"), f2->input("Value1"));
        f2->set_value2(2.0f);
        auto* clear = mb.math(ccl::NODE_MATH_MULTIPLY_ADD, true);
        g->connect(f2->output("Value"), clear->input("Value1"));
        clear->set_value2(-0.35f);
        clear->set_value3(0.96f);
        surface = mb.add(mb.transparent({0.0f, clear->output("Value")}),
                         mb.emission(mb.scale(glow_colour, {0.0f, glow_v})));
        break;
    }
    case ModeShading::Resin:
        surface = resin_surface(mb, m, kind, p, colour);
        break;
    }
    // Cut-outs pass straight through.
    surface = mb.mix(mb.transparent({1.0f, nullptr}), surface, alpha);
    g->connect(surface, g->output()->input("Surface"));

    if (albedo_aov && !ground) {
        auto* aov = g->create_node<ccl::OutputAOVNode>();
        aov->set_name(ccl::ustring(albedo_aov));
        b.set_or_link(aov->input("Color"), colour);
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
