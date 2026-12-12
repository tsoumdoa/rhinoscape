# Materials (F6)

Rhinoscape translates Rhino's physically based (PBR) materials and the legacy
material types into one Principled BSDF per material. The plugin reads the
material and its child-slot textures, the protocol carries them in
`MaterialUpsert`, and the core builds the Cycles shader graph. The reference
backend stores the same fields but ignores textures when it renders.

Native API: `rs_material_desc` and `rs_texture_desc` in API 0.5
([core.h](../core/include/rhinoscape/core.h)). Wire format: the optional
`MaterialUpsert` extension block ([protocol.md](protocol.md)).

## Material types

| Rhino type | Translation |
|---|---|
| Physically Based | Base colour, metallic, roughness, specular, specular tint, anisotropy and rotation, sheen and sheen tint, clearcoat and clearcoat roughness, subsurface (colour and radius), opacity (as transmission with the opacity IOR), alpha and emission. Opacity roughness raises roughness when the material is transmissive. |
| Plaster | Diffuse colour, roughness 0.95, low specular. |
| Plastic, Paint | Diffuse colour, roughness from shine (at most 0.7). |
| Metal | Metallic 1, tinted by the reflection colour (or the diffuse colour when the reflection colour is black or white), roughness from shine. |
| Glass, Gem | Transmission 1, tint from the transparent colour, IOR from the material (gem defaults to 2.42), roughness 0. |
| Emission | Emission colour (the diffuse colour when the emission colour is black), strength 1. |
| Custom, Picture, unknown | Diffuse colour, roughness from shine, specular from reflectivity, transparency as transmission tinted by the transparent colour. |
| None assigned | Rhino's white default (roughness 0.9). |

Colours are converted from sRGB to linear. Any legacy material with a
non-black emission colour also emits.

## Textures

Each enabled child slot with a texture becomes one texture record. Image
textures keep their own file. Procedural textures (and anything Rhino can
only simulate) are baked by Rhino's texture simulation at 1024 pixels.

| Rhino slot | Core slot | Notes |
|---|---|---|
| Diffuse, PBR Base Color | `BASE_COLOR` | Also sent in the M0 `base_color_texture` field for old receivers. |
| PBR Metallic, Roughness, Specular, Specular Tint | `METALLIC`, `ROUGHNESS`, `SPECULAR`, `SPECULAR_TINT` | Luminance replaces the scalar, blended by amount. |
| PBR Opacity | `TRANSMISSION` with `INVERT` | White is opaque. |
| PBR Alpha, legacy Transparency | `ALPHA` | White is opaque, black is cut out. |
| PBR base colour alpha ("use base colour alpha") | `ALPHA` with `ALPHA_CHANNEL` | Only when there is no explicit alpha texture. |
| PBR Emission | `EMISSION` | Turns emission on (strength 1) if it was off. |
| Bump (legacy and PBR) | `BUMP`, or `NORMAL` for normal maps | Normal map when Rhino flags it or the file name says so (`normal`, `_nrm`, `_nor`, `_n`). `_dx`, `normaldx` or `directx` in the name selects the DirectX (green-down) convention. |
| PBR Clearcoat, Clearcoat Roughness, Clearcoat Bump | `CLEARCOAT`, `CLEARCOAT_ROUGHNESS`, `CLEARCOAT_BUMP` | Clearcoat bump drives the coat normal only. |
| PBR Sheen, Sheen Tint | `SHEEN`, `SHEEN_TINT` | |
| PBR Subsurface, Subsurface Scattering colour | `SUBSURFACE`, `SUBSURFACE_COLOR` | |
| PBR Anisotropic, Anisotropic Rotation | `ANISOTROPIC`, `ANISOTROPIC_ROTATION` | |
| PBR Displacement | `DISPLACEMENT` | See below. |
| Environment, PBR Ambient Occlusion, Opacity IOR, Opacity Roughness, Subsurface Radius | not used | Logged with `RHINOSCAPE_VERBOSE=1`. |

PBR materials read only their PBR slots plus Bump; legacy materials read
Diffuse, Transparency and Bump. If two Rhino slots map to one core slot, the
first wins.

**Amount.** Rhino stores slot amounts as percentages. The plugin divides by
100 and clamps to 0..1. Bump, normal and displacement allow up to 1,000 %
(strength 10). An amount of 0 drops the texture.

**Colour space.** Base colour, emission and subsurface colour textures are
read as sRGB, unless Rhino marks the texture linear (`LINEAR` flag) or the
file is `.exr` or `.hdr`. All other slots are read as data.

**Mapping.** Rhino's texture repeat, offset and rotation
(`LocalMappingTransform`) are sent as a 3×4 affine in the texture `transform`.

| Rhino projection | Core projection |
|---|---|
| Mapping channel (UV) | `UV`: the transform acts on (u, v, 0). |
| WCS | `WORLD_PLANAR`: the transform acts on the world position. |
| WCS box | `WORLD_BOX`: box projection with a 0.1 blend. |
| View, screen, environment | `UV` (not supported; falls back to the mesh UVs). |

Rhino WCS repeats are per metre, matching the core's world coordinates.
In the live millimetre test, a 1.83 m oak tile produced a repeat of 0.546448
on both axes. Only mapping channel 1 (the render mesh's
UVs) is available. Textures set to clamp rather than repeat use `CLAMP`, which
also makes the area outside the image show the material's own value.

## Bump, normal and displacement

Bump maps use a Cycles bump node with strength = amount (at most 1) and a
distance of 1 cm × max(1, amount). Normal maps use a tangent-space normal map
node; Cycles generates MikkTSpace tangents from the UVs. Normal maps are
applied first and bump is layered on top.

PBR displacement maps a white texel at 100 % to 1 cm (`displacement_scale` =
0.01 m × amount) with black as zero (`displacement_midlevel` 0). The plugin
asks for bump-only displacement (`RS_DISPLACE_BUMP`), which needs no extra
geometry. The API also offers true displacement (`RS_DISPLACE_TRUE`), which
moves vertices and therefore needs a dense render mesh.

## Glass and transparency

Transmission uses the material's IOR. A closed glass object refracts
normally. Single-surface glass (an open mesh, such as a window pane modelled
as a surface) would otherwise refract as if it were the edge of a solid
block. The core checks each transmissive object's mesh: when the mesh is open
it uses a thin-walled variant of the material, which tints and passes light
without bending it. A mesh is closed when every edge is shared by an even
number of triangles after welding identical positions. The check is cached
per mesh, and opaque materials are never checked.

`ALPHA` cuts out geometry (leaves, perforated panels). It is independent of
transmission.

## Live testing

Set `RHINOSCAPE_VERBOSE=1` before starting Rhino. The plugin log
(`%LOCALAPPDATA%\rhinoscape\logs\plugin.log`) then lists, per material, each
texture's Rhino slot, raw amount, normal-map and linear flags, projection,
repeat, mapping channel and file.

Protocol names (`Rhinoscape.Protocol`):

- `MaterialUpsert`: `SpecularTint`, `Anisotropic`, `AnisotropicRotation`,
  `Sheen`, `SheenTint`, `Clearcoat`, `ClearcoatRoughness`, `Subsurface`,
  `SubsurfaceColor`, `SubsurfaceRadius`, `DisplacementScale`,
  `DisplacementMidlevel`, `DisplacementMethod`, `Textures`, `HasExtension`,
  `TextureFor(slot)`.
- `MaterialTexture`: `Slot` (`TextureSlot`), `Path`, `Amount`, `Flags`
  (`TextureFlags`), `Projection` (`TextureProjection`), `Transform` (12 floats
  or null for identity), `BoxBlend`.

Native names: `rs_material_desc.specular_tint`, `anisotropic`,
`anisotropic_rotation`, `sheen`, `sheen_tint`, `clearcoat`,
`clearcoat_roughness`, `subsurface`, `subsurface_color`, `subsurface_radius`,
`displacement_scale`, `displacement_midlevel`, `displacement_method`,
`texture_count`, `textures`; `rs_texture_desc.slot`, `path`, `amount`,
`flags`, `projection`, `transform`, `box_blend`.

Things to confirm in Rhino, since RhinoCommon does not document them:

- Slot amounts arrive as 0..100 (the log shows the raw value).
- `LocalMappingTransform` maps texture space the same way for UV and WCS
  (compare a 2× repeat and a rotated WCS texture against Rhino Raytraced).
- Legacy transparency textures: white opaque, black transparent.
- Normal maps without Rhino's normal-map flag are detected by name.
- PBR subsurface radius is in model units.

## Limitations

- One UV set (mapping channel 1). Other channels, view, screen and
  environment projections fall back to it.
- Texture changes inside an image file on disk are not detected until the
  material changes in Rhino.
- Rhino's ambient occlusion, environment and opacity IOR/roughness textures
  are ignored, as is legacy reflection or refraction glossiness.
- Up to 64 textures per material.
