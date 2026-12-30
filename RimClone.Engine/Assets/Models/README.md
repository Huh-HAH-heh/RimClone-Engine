# Model assets

The engine recursively imports every `.glb` and `.gltf` below this directory.
The recommended CC0 starter set is downloaded by:

```powershell
.\scripts\download_kenney_glb.ps1
```

The build runs the same script automatically on Windows when
`blocky-characters/character-a.glb` is absent. Source subfolders are preserved
because some glTF files reference sibling files under `Textures/`.

The loader imports node world transforms and the `BaseColor` material factor for
each primitive. It exposes block aliases for the hull, engines, reactor, storage
and turret/cockpit. For character GLBs it also looks for semantic node names
containing `head`, `body`, `arm` and `leg`; these meshes are attached to the
existing procedural gait points. When semantic parts are absent, the complete
character mesh and procedural worker skeleton remain available as fallbacks.

The Kenney downloads are pinned to revision
`3694c6879e487c108f55677be7dd2ca75b07cc3b`. The set includes a blocky character,
a mini-character, spacecraft, turrets, hangars and station modules. These models
are visual assets: CubeGrid collision continues to use Jolt primitive and convex
shapes rather than imported triangle-mesh collision.

All imported geometry is uploaded once into the persistent entity geometry SSBO;
it is not re-uploaded per frame.
