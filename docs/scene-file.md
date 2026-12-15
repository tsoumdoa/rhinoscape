# Scene files (`.rsscene`)

A scene file holds one complete scene as the render core receives it: meshes, instances,
materials, layers, camera and lighting. The app writes one from a live Rhino session and both
the app and `rscore-cli` can render it again without Rhino. Use it to repeat a render while
changing renderer code, to compare builds and to report a problem with the exact scene.

A scene file refers to texture and panorama images by absolute path. It renders the same on the
machine that wrote it. Elsewhere, missing images fall back to the plain material colour.

## Layout

Version 1. All values are little-endian. `str` is a `u32` byte count followed by that many
UTF-8 bytes with no terminator. Colours are linear Rec.709. Lengths are metres. Matrices are
4 × 4, row-major, column-vector convention, as in `core.h`.

| Section | Fields |
| --- | --- |
| Header | 8 bytes `RSSCENE\0`, `u32 version` = 1, `u32 flags` = 0 |
| Camera | `u32 present`. If 1: `i32 projection` (0 perspective, 1 parallel), `f64 eye[3]`, `f64 target[3]`, `f64 up[3]`, `f64 fov_y_deg`, `f64 ortho_height`, `f64 lens_shift[2]`, `f64 near_clip`, `f64 far_clip`, `f64 frustum_aspect` (width / height of the source viewport, 0 = unknown) |
| Environment | `u32 present`. If 1: `i32 kind` (`rs_env_kind`), `f32 sky_color[3]`, `f32 strength`, `f64 sun_direction[3]`, `f32 sun_strength`, `f32 sun_angle_deg`, `str hdri_path`, `f32 hdri_rotation_deg`, `u32 ground_shadow_catcher`, `u32 ground_mode`, `f64 ground_elevation`, `u32 light_count`, then per light: `u32 kind`, `f32 color[3]`, `f64 location[3]`, `f64 direction[3]`, `f64 u[3]`, `f64 v[3]`, `f32 power`, `f32 spot_angle`, `f32 smooth`, `u32 cast_shadows` |
| Layers | `u32 count`, then per layer: `u32 id`, `f32 color[3]`, `u32 visible`, `u32 flags` (`rs_layer_desc.flags`), `str full_path` |
| Materials | `u32 count`, then per material: `u32 id`, `str name`, `f32 base_color[3]`, `f32 metallic`, `f32 roughness`, `f32 specular`, `f32 transmission`, `f32 ior`, `f32 alpha`, `f32 emission_color[3]`, `f32 emission_strength`, `u32 thin_walled`, `f32 specular_tint`, `f32 anisotropic`, `f32 anisotropic_rotation`, `f32 sheen`, `f32 sheen_tint`, `f32 clearcoat`, `f32 clearcoat_roughness`, `f32 subsurface`, `f32 subsurface_color[3]`, `f32 subsurface_radius`, `f32 displacement_scale`, `f32 displacement_midlevel`, `u32 displacement_method`, `u32 texture_count`, then per texture: `u32 slot`, `str path`, `f32 amount`, `u32 flags`, `u32 projection`, `f32 transform[12]`, `f32 box_blend` |
| Meshes | `u32 count`, then per mesh: `u64 id`, `u32 vertex_count`, `u32 triangle_count`, `u32 has_normals`, `u32 has_uvs`, `f32 positions[3 × vertex_count]`, `f32 normals[3 × vertex_count]` if present, `f32 uvs[2 × vertex_count]` if present, `u32 indices[3 × triangle_count]` |
| Instances | `u32 count`, then per instance: `u64 id`, `u64 mesh_id`, `f64 transform[16]`, `u32 material_id`, `u32 layer_id`, `u32 object_index`, `u32 visible`, `u32 cast_shadows` |

A material's single base-colour image is written as a texture record in slot 0 with amount 1.
A texture transform of all zeros means identity. A reader rejects any other version and any
file that ends early.
