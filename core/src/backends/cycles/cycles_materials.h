// Material translation for the Cycles backend: rs::Material (rs_material_desc)
// to a Principled BSDF shader graph with image textures, bump, normal and
// displacement maps. See docs/materials.md for the mapping.
#pragma once

#include "backend.h"

#include <memory>

namespace ccl {
class ShaderGraph;
}

namespace rs::cycles {

// Bump height (metres) of a full black-to-white step at amount 1.
constexpr float kBumpDistance = 0.01f;

struct GraphOptions {
    const char* albedo_aov = nullptr; // name of the AOV that receives the base colour, or null
    bool force_thin_walled = false;   // thin-walled variant for transmissive single-surface meshes
};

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

// Whether a UTF-8 path names an existing regular file.
bool file_exists_utf8(const std::string& path);

} // namespace rs::cycles
