// Material translation for the Cycles backend: rs::Material (rs_material_desc)
// to a Principled BSDF shader graph with image textures, bump, normal and
// displacement maps. See docs/materials.md for the mapping.
#pragma once

#include "backend.h"

#include <array>
#include <memory>
#include <vector>

namespace ccl {
class ShaderGraph;
}

namespace rs::cycles {

// Bump height (metres) of a full black-to-white step at amount 1.
constexpr float kBumpDistance = 0.01f;

struct GraphOptions {
    const char* albedo_aov = nullptr; // name of the AOV that receives the base colour, or null
    bool force_thin_walled = false;   // thin-walled variant for transmissive single-surface meshes
    float bevel_radius = 0;           // > 0: soft edges, rounds hard edges in shading (metres)
};

// Bevel node samples for soft edges (RS_RENDER_SOFT_EDGES).
constexpr int kBevelSamples = 8;

// Builds the surface (and displacement) graph of one material. Textures whose
// file does not exist are skipped, so a missing file never renders magenta.
std::unique_ptr<ccl::ShaderGraph> build_material_graph(const Material& m, const GraphOptions& opt);

// True when the material has a displacement texture with a non-zero scale.
bool has_displacement(const Material& m);

// True when single-surface (open) meshes should use a thin-walled variant:
// a transmissive material that is not thin-walled already.
bool wants_thin_variant(const Material& m);

// True when every edge of the mesh is shared by an even number of triangles,
// after welding vertices with identical positions (Rhino render meshes split
// vertices along creases). Open surfaces such as a single glass pane are not
// closed.
bool mesh_is_closed(const Mesh& m);

// ---- API 0.7 render modes -------------------------------------------------
//
// Shading of the surface-override and stylised modes. One graph per material
// (and per kind below); everything that depends on the render settings is in
// ModeGraphParams, so a settings change rebuilds graphs in place.

enum class ModeShading {
    PhotoOverride, // Photo with surface clay / layer: matte diffuse of the override colour (opaque only)
    Ao,            // unlit: surface colour x occlusion^strength
    Toon,          // cel bands from the key light (the scene's sun lamp) with cast shadows
    Xray,          // see-through shells whose grazing edges glow
    Resin,         // lit: tinted, frosted see-through resin over a matte plastic body, by opacity
};

enum class VariantKind : uint32_t {
    Material = 0, // an object's own material
    Glass = 1,    // a material on a glazing layer: always see-through
    Ghost = 2,    // ghosted layer (the material passed is the ghost glass)
    Ground = 3,   // the generated ground (AO, Toon): matches the background
};

struct ModeGraphParams {
    ModeShading shading = ModeShading::PhotoOverride;
    rs_surface surface = RS_SURFACE_MATERIAL;
    std::array<float, 3> clay{0.8f, 0.8f, 0.8f}; // resolved override colour (or x-ray glow)
    float color_amount = 1;                      // AO, Toon with material/layer: colour over clay, 1 = full
    float ao_distance = 1, ao_strength = 1;
    int ao_samples = 4;                          // occlusion rays per shading point and sample
    uint32_t bands = 3;
    float bevel_radius = 0;                      // PhotoOverride and Resin soft edges, 0 = off
    float resin_opacity = 1;                     // Resin: the global opacity (resin_opacity in backend.h)
    std::array<float, 3> ground{1, 1, 1};        // ground colour (AO, Toon)
    bool ground_cutout = false;                  // AO + transparent film: ground keeps only the occlusion
    bool operator==(const ModeGraphParams&) const = default;
};

std::unique_ptr<ccl::ShaderGraph> build_mode_graph(const Material& m, VariantKind kind, const ModeGraphParams& p,
                                                   const char* albedo_aov);

// Toon tone levels and thresholds: rs::toon in key_light.h.

// Materials that keep their own shader under a surface override in Photo:
// transmission, alpha below 1, alpha or transmission textures, emission.
bool keeps_own_shader(const Material& m);
// Clear glass for the stylised modes (AO, Toon, X-ray): see-through and
// excluded from occlusion and cast shadows.
bool glass_like(const Material& m);

// Whether a UTF-8 path names an existing regular file.
bool file_exists_utf8(const std::string& path);

} // namespace rs::cycles
