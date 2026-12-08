# Repo layout

Clone this repo as the `_patch` folder inside the prebuilt UDK Object Generator folder: the build scripts take
`Eliot.UELib.dll`, `ICSharpCode.SharpZipLib.dll` etc. from the parent folder, and `build-app.ps1` expects
RLUpkSuite 1.1.1 at `D:\Projects\Rocket\RLUpkSuite-1.1.1-master`. Output goes to `bin\` (ignored).
Branch `main` = the original source; `git diff main patches-2026-11` shows every change below. The `.csproj`
files and `app/config.cfg` are kept from the original but the build scripts compile the `.cs` files directly.

# RLUPKT.Core patch (2026-11-19)

UDK Object Generator stopped loading RL maps after RL moved its packages to **licensee version 34**
(`Park_P.upk` etc.): Generate sat on "Loading package ..." using 17 GB+ RAM.

## Cause
- Licensee 34 packages store each compressed-chunk record with **12 extra bytes** (36 instead of 24).
  RLUPKT read every record after the first misaligned, so it hit garbage offsets and sizes.
- RLUPKT treated that error as "wrong AES key" and retried all ~1100 keys in keys.txt. Each retry
  read the file again and allocated multi-GB buffers (`TArray` did `Capacity = <garbage length>`).

Versions in CookedPCConsole on 2026-11-19: 29 / 31 / 32 use 24-byte records, 34 uses 36
(every `_P` map is 34). The few 33 packages are cosmetics whose key is in neither key list.

## Changes (`git diff main -- RLUPKT.Core`)
- `FCompressedChunkInfo`: reads the 12 extra bytes when `LicenseeVersion >= 34`.
- `UPKFile.Decrypt`: picks the key by checking the decrypted name table, then unpacks once. It
  keeps the original contract: it never throws and returns `NoMatchingKeys` on failure, so
  Eliot.UELib still skips RL's plain `EngineMaterials` / `EngineResources` as it did before.
- `TArray`: rejects negative lengths and caps the up-front `Capacity`.
- `AESKeys`: reads keys.txt from beside the DLL first, and skips blank or invalid lines.

## Build / install / revert
- Build: `powershell -File build.ps1` (VS 2022 Roslyn + .NET Framework 4.7.1 reference assemblies,
  no .NET SDK needed). The output goes to `bin\RLUPKT.Core.dll`.
- Installed by copying it over `..\RLUPKT.Core.dll`. The original is `..\RLUPKT.Core.dll.orig`.
- Also: `..\UDKObjectGenerator.runtimeconfig.json` has `"rollForward": "Major"` because this PC has
  no .NET 6 Desktop runtime (original: `.json.bak`). `..\keys.txt` gained 4 keys from
  ShinyEmii/Toga-Files `aes.txt` (original: `keys.txt.bak`).

# App patch: prefab-placed actors (2026-11-19)

Prefab instances in RL maps store only the properties that differ from their archetype. The rest
(Location, Rotation, StaticMesh, Materials, ...) lives on the archetype inside the map's embedded
`Standard_Common_Prefab`. The generator hard-codes the engine `Default__` archetype, so before this fix
those actors pasted at the origin and with no mesh. In Park_P and Stadium_P that was 67 objects: all
9 PlayerStart_TA (spawns), 29 StaticMeshActor and 29 StaticMeshActor_SMC (boost pads, field/goal
collision, Plane32768).

- `app/NameTable/ArchetypeProperties.cs` (new): walks the object's archetype chain. It follows exports
  in the same package and stops at `Default__` templates and imports. It adds every top-level property
  the object doesn't set itself. A dynamic array on the instance replaces the archetype's array as a
  whole, and links to the archetype's own sub-objects are skipped.
- `app/NameTable/BaseNameTable.cs`: `TextObject = ArchetypeProperties.AddInherited(uObj, uObj.Decompile());`
- `app/` = the `udkobjectgenerator` branch at 96b5bc3 (matches the shipped DLL; untouched copy on
  branch `main`) + those two changes + `AssemblyInfo.cs`.
- Checked on Park_P and Stadium_P: exactly those 67 actor blocks change, with lines only added. The 9
  spawn Locations and the 29 meshes match an independent parse of the package.

# App patch: painted vertex colours (2026-11-19)

Placed meshes can have their own painted vertex colours (UE3 mesh paint), stored in native StaticMeshComponent
data that UELib does not read, so they never reached the T3D. Park_P's fog cylinders (FogCylinder_Mat:
translucent, unlit, colour and opacity from vertex colour) carry 30-45% alpha tints there. Without them they
pasted 100% opaque and white, in UDK and in game.

- `app/PaintedVertexColors.cs` (new): after generation, loads the package with RLUpkSuite's Core
  (`D:\Projects\Rocket\RLUpkSuite-1.1.1-master`). For every painted StaticMeshComponent in the level, it adds UDK's
  own copy/paste line inside that component's block:
  `CustomProperties CustomLODData LOD=0 ColorVertexData(18)=(51b13800,...)` (format taken from UDK.exe).
  It maps names (Core shows the raw FName number, T3D uses number-1) and only writes when the block's StaticMesh
  matches.
- UDK only accepts the line if the component already has that LOD slot. `ImportCustomProperties` (UDK.exe Win32
  0xCE1830) does not grow `LODData`; an index >= LODData.Num() logs "CustomProperties Syntax Error" (seen 45/45 on
  the first paste). `LODData` is `serializetext`, so each painted block first gets `LODData(0)=()`, which creates
  the slot. The colour parser (0xCE0A30) reads exactly 8 hex digits + 1 separator per colour, after `)=(`.
- Components are matched by their full path from the block's `// Reference: ...'<path>'` comment, not by name
  alone. Names repeat across actors (Park: `StaticMeshComponent_144` in 4 advert-strip actors,
  `StaticMeshComponent_114` in 3 InterpActor glows, painted differently). Park_P: 52 painted, 0 skipped.
- `app/MainForm.cs`: calls it at the end of Generate (failures are logged and skipped).
- Park_P check: 45 components painted (all 4 fog cylinders with their exact RL colours), lines only added.

**Red/blue fix (2026-11-20):** RLUpkSuite's Core reads the colour buffer's raw bytes as R,G,B,A, but UE3 on PC stores
FColor as B,G,R,A. Until this fix every painted mesh pasted with red and blue swapped. Park's fog cylinders (blue haze
at 30-45%) rendered orange, which put a warm veil over everything past the stands: trees gold, mountains tan, city
brown. `ColorHex` now writes A,B,G,R from Core's fields. Checked against Park_P's raw (decrypted) bytes: the first
tree colour is `4D 00 68 08` in RL and in a UDK save of the fixed paint. Only the 66 ColorVertexData lines of the
Park_P output change. Core's tagged Color *properties* (LightColor, fog colours) are read correctly.
Maps pasted before the fix can be repaired without re-pasting: `tools/swap_paint_rb.py` swaps R/B in each
StaticMeshComponent's colour buffer + PaintedVertices of an uncompressed .udk and writes a copy (used for
new_park4 -> new_park5). Run from `tools/`: `python swap_paint_rb.py . in.udk out.udk` (it uses the `udk_pkg.py` reader
beside it). Run it only once per map: a second run swaps the colours back.

**Lighting-channel switch removed (2026-11-20):** `DynamicLightingWithoutLightmapUvs` (meshes whose lightmap UVs were
cooked away -> `Static=false,Dynamic=true`, 75 in Park) is no longer called; the output keeps RL's own channels. It only
helped a Lightmass bake, and RL ports should be built with WorldInfo > Force No Precomputed Lighting instead (no
lightmaps, lights marked built, like RL). In game the switched meshes lost the sun: with the skylight off (test map
new_park7_skyoff) the mountains, boost pads and light poles went dark, while Static-channel trees were unchanged, and
with it on they got RL-less skylight (flat, washed-out). For already-pasted maps, `tools/channels_to_static.py` renames
the Dynamic channel tag to Static on the listed meshes (same size; new_park6 -> new_park8: 75 components, the 9 that
RL itself has on Dynamic left alone). Recommended RL-port lighting: paste Park_P_lights.t3d, tick Force No Precomputed
Lighting, Build Lighting once.

Build: `powershell -File build-app.ps1` (VS 2022 Roslyn against the installed .NET 9 runtime, the shipped
`..\Eliot.UELib.dll` and RLUpkSuite's Core.dll) produces `bin\UDKObjectGenerator.dll`. Install:
copy it over `..\UDKObjectGenerator.dll` (original `..\UDKObjectGenerator.dll.orig`), copy the RLUpkSuite DLLs
listed in `bin\runtime-dlls.txt` next to it, set `..\UDKObjectGenerator.runtimeconfig.json` to net9.0 / 9.0.0
(NETCore + WindowsDesktop, `rollForward: Major`), and keep `..\UDKObjectGenerator.deps.json` renamed to `.bak`.
With the deps.json in place .NET won't load the app-local Core DLLs.
Revert everything: restore the `.orig` / `.bak` files beside the app (and the net8.0 runtimeconfig).

# App patch: height fog actor (2026-11-19)

`NameTable/ExponentialHeightFog.cs` skips the fog actor's own `begin object` line with a regex that needed at least one
character after `ExponentialHeightFog` (`\w+`). Park_P's actor is named plain `ExponentialHeightFog`, so the line was kept
and written out as a second, bogus component block. UDK then saved the actor without its fog component (new_park3.udk:
an `ExponentialHeightFog` export, no `ExponentialHeightFogComponent`). RL's blue haze (OppositeLightColor 124/194/255,
FogMaxOpacity 0.75, StartDistance 4096) was missing, so the distant trees, mountains and city rendered warm/yellow.
Fix: `\w*`. Checked on Park_P: the output differs from before only by that removed line; all 9 fog values plus the
actor's Location (FogHeight follows the actor's Z) come through. Paste-ready block for an existing map:
`D:\Projects\Rocket\RLDummyTools\out\Park_P_fog.t3d`.

Dummy assets for UDK (sky, Circle_Sprite, FutureTech MIC, an up-to-date Park_P with a translucent fog
material) are made with `D:\Projects\Rocket\RLDummyTools` (see its README).

# Baked lighting transplant (2026-11-20)

RL's cooked maps are Lightmass-built. RLUpkSuite's Core shows every light map as type "None", which hid this: Park_P's
meshes carry 109 1D vertex light maps (trees, bushes, buildings...) and 66 2D texture light maps (4 LightMapTexture2D
in the map: DirectionalMaxComponent0_1/_2, NormalizedAverageColor0_1/_2), lit by the sun and the up-fill. A pasted map
has none, so in game its static scenery got no light at all (flat yellow trees, dark mountains); the sun only lit movable
things. `tools/transplant_lightmaps.py` copies RL's light maps into a pasted map:

1. `RlDummy --out <dir> rawdump Park_P class:StaticMeshComponent class:LightMapTexture2D` (raw decrypted exports)
2. parse them with `tools/rl_lod.py` into a pickle (RL layout: bulk data has no OffsetInFile; no simple samples)
3. `python transplant_lightmaps.py --map new_park11.udk --out new_park12.udk --rl-lods rl_lods.pkl
   --t3d <generator output the map was pasted from> --textures RLDummyTools\out\Park_P.upk
   --rl-tex 2486=DirectionalMaxComponent0_1 --rl-tex 2487=DirectionalMaxComponent0_2
   --rl-tex 2488=NormalizedAverageColor0_1 --rl-tex 2489=NormalizedAverageColor0_2
   --light "188,237,255=<sun LightGuid hex>,<sun LightmapGuid hex>" --light "70,135,94=<up-fill ...>"`
   (GUID hex = struct.pack('<4i', A, B, C, D) of the values `RlDummy dump Park_P DirectionalLightComponent all` prints;
   Park sun: 963548284 1140130069 -318976596 -852697667 / 277891129 1233244282 -18702685 -1189333885,
   up-fill: 488053687 1144673056 -1969730926 -390734128 / 1890853561 1283417038 -430139486 1779522765)

Components are matched to RL's by mesh + actor Location/Rotation/DrawScale3D against the T3D's `// Reference:` paths
(Core names are one higher; UELib prints raw number 1 as no suffix). The textures can't be imported from RL's Park_P
(they're private objects; UE3 refuses private imports outside the editor), so they become private exports of the map,
rebuilt in exactly the form UDK writes (park2's own light maps as the template). The map file is rebuilt with new
names/imports/exports and every table offset, SerialOffset and bulk OffsetInFile recomputed. Checks on new_park12:
only the 174 components + 2 light components changed, every 1D sample block is byte-identical to RL's, every mip is
RL's. Don't Build Lighting in a transplanted map (that replaces RL's bake with a dummy-material one).

# App: Finish map button (2026-11-20)

"Finish map ..." under Generate (hover for the explanation) does the baked-lighting transplant inside the app, in C#
(`app/FinishMap.cs`; the Python tools are the reference). Flow: Browse to the RL map (.upk) -> Generate -> paste into UDK
with the map's lights -> save the .udk -> Finish map -> pick the saved .udk -> it writes `<name>_finished.udk` (never
overwrites the input). It reads RL's light maps, light map textures and light GUIDs straight from the RL package through
RLUpkSuite's Core (raw decrypted bytes), regenerates the T3D in memory to match components, and rewrites the package.
Checked headless on Park_P: park11 -> 108 1D + 66 2D light maps, 4 textures, 2 lights in 2.5 s; every component equal in
meaning to the Python result that was confirmed in game (new_park12), other objects byte-identical, texture data equal.
Notes: textures get NetIndex -1 (as UDK's own bakes); a map that already has light maps is refused. Headless test:
`tools/finish_test` (see below).

## Lights in Generate (2026-11-20)

"Lights" in the types list (or nothing selected) appends the RL map's lights to the T3D (`app/RlLights.cs`). Cooked maps
keep them in StaticLightCollectionActors (LightComponents + native LightComponentMatrixes that UELib doesn't read), so
they're read through RLUpkSuite's Core: location from the matrix, rotation from its axes, every tagged property (colour,
brightness, radius, channels with Core's name numbers -1, LightmassSettings, bEnabled...) plus RL's LightGuid /
LightmapGuid. Each becomes a plain light actor (DirectionalLight / PointLight / SpotLight / SkyLight, Toggleable / Movable /
Dominant variants) with its component in the class's own slot (Sprite is slot 0; PointLight 3, SpotLight 5, Directional
and Sky 1; checked against UDK's .uc defaults; a wrong slot crashes UDK on save) and Tag="RL_<name>". Park_P: 3 lights,
Outlaw_P: 14 (1 sun, 10 point, 3 sky; 4 point lights are bEnabled=False in RL too).

Finish map gives RL's GUIDs to the map's lights for every RL light the placed light maps were built with: first by an exact
LightmapGuid match (lights pasted from Generate carry it), else same class + colour (nearest; unique or < 64 uu). Lights it
can't find are listed in one note: without them the bake still lights the meshes but cars and ball stay dark.

## Dropped references (2026-11-20)

UDK drops an asset reference at paste time when its dummy package lacks the asset (the property is saved as None), and in
RL a None material falls back to the mesh's default: checkerboards. Finish map puts back Materials(i) and
PhysMaterialOverride from the regenerated T3D wherever the saved component has None (or no entry), adding the import chain
(`UdkPackage.EnsureImport`). Paths are used as RL's own map has them: e.g. Outlaw_P's PhysicalMaterials.World.Metal is an
import there too. Dead Eye (Outlaw_P): 4 OL_Field_Walls -> Outlaw_NetFence_MIC, 6 PhysMaterialOverride -> World.Metal.
InvisiTekMaterials is NOT restored: UDK's StaticMeshComponent has no such property (it isn't even in a saved map's name
table), which is what Generate's "Use invisitek materials" works around; Finish map regenerates with that option as it is
ticked, so restored slots get the same materials as the paste. The finished map must not be re-saved in UDK (UDK would
drop the restored references again).

## World look, light validity, net objects (2026-11-20, after Dead Eye's first in-game test)

Dead Eye finished vs the real map in game: no car shadow, flat dull ground, no bloom on the boost pads. Causes and fixes:
- UDK saves pasted lights with `bPrecomputedLightingIsValid=False` (unbuilt); RL's are valid. An unbuilt sun casts no
  car shadow (Park only got its shadow after a build). Finish map now sets it True on every light it matches to an RL
  light: same LightmapGuid, else same class + colour at the RL light's place (< 64 uu; RL lights outside the bake have no
  GUIDs), else for baked lights the only same-colour one. Dead Eye: 14/14.
- A T3D paste can't set WorldInfo, so a pasted map keeps its template's look (Jack's: bEnableBloom=False, grey shadows).
  Finish map (`app/RlWorldLook.cs`) copies RL's WorldInfo DefaultPostProcessSettings + Character* lighting values
  byte-for-byte from the RL package (RL's tags re-encoded with the map's names; tagged structs recursed, raw structs only
  for always-raw types like Vector/LinearColor) and drops ours (plus MyMapInfo, bMapNeedsLightingFullyRebuilt), and adds
  a MapInfo_TA under WorldInfo with RL's WorldColors (EnvironmentA/B, SunLight, WorldLight: car/ball lighting) and
  MinStadiumBrightness. Object references (ArenaSoundSettings, CrowdSounds) are skipped.
- The generation's NetObjectCount stayed at the input's export count, so RL logged "AddNetObject ... invalid NetIndex" for
  every added texture. Now NetObjectCount = export count and new exports get NetIndex = their export index (as UDK saves).

## Wind in Generate (2026-11-20)

Park's poplars (and Outlaw's plants) sway because their materials read the level's wind through UE3's
WindDirectionAndSpeed node; RL's maps have a WindDirectionalSource (Park and Outlaw identical: Strength 0.75, Speed 0.5,
Rotation (0,-4096,16384), DrawScale 8). The generator never pasted it, so every new_park port had still trees (Jack's
older Park_P_Swapper_V3 had a hand-placed one). "Wind" in the types list (or nothing selected) now writes RL's
WindDirectionalSource / WindPointSource actors (`RlLights.WindT3D`; component slot 1 / 2 after the Info sprite).
Paste-ready copy: Blend2UDK3\Claude outputs\park-port\wind1\RL_wind.t3d. Not lighting: no build or Finish map needed for
it, but a map with restored references (Dead Eye) must be finished again after the paste.

## Name_0 references (2026-11-20)

UELib reads a stored FName number and subtracts one, then adds a suffix only when the result is above zero, so UE3's
`Name_0` (stored 1) prints as plain `Name` (`Unreal-Library-master\...\Core\Types\UName.cs`, `_Text`). Asset references
printed that way don't resolve in UDK and the paste drops them: Street_P's 248 grass clumps
(`Street_Assets00.Grass.Grass` is really `Grass_0`) and Outlaw_Oasis_P's 212 (`OL_Grass_0`). The shipped
Eliot.UELib.dll (Mar 2023) is left as it is; `app/NameNumbers.cs` rebuilds every object's path with its real numbers
(UName's private `_Number` by reflection) and rewrites each `Class'Path'` in the T3D whose printed path belongs to one
object, skipping case-only differences and the `// Reference:` lines (Finish map and painted colours match those in
UELib's form). Checked on all 115 RL maps: 689 lines corrected (460 grass meshes, 229 references to RL level objects like
`Pylon_Soccar_TA_0`), every asset reference still resolves; Finish map output on park11 and dead_eye byte-identical.

## Headless test (tools/finish_test)

`build.ps1 <out dir>` compiles FinishTest.cs to `<out dir>\FinishTest.dll`; put a copy of the app (UDKObjectGenerator.dll +
its dependencies, keys.txt) and `FinishTest.runtimeconfig.json` there. Then
`dotnet FinishTest.dll <RL map.upk> <saved.udk> <out.udk> [ivtk]` runs Generate + Finish map and prints the report, and
`dotnet FinishTest.dll lights <RL map.upk> <out.t3d>` writes just the lights. Checks on 2026-11-20: park11 finished
byte-identical to the build confirmed in game; dead_eye.udk -> 801 1D + 77 2D light maps, 22 textures, 10 references
restored, strict parse OK (transplant_lightmaps.Package) and every component's LOD data reads back.
