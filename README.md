# FREE AVATAR OPTIMIZER

A Unity editor tool that makes an optimized avatar clone. It combines meshes and packs their textures into an atlas while keeping your source avatar and assets intact.

[Download the Unity package](https://github.com/bingbongs/free-avatar-optimizer/releases/download/v1.1.0/FREE-AVATAR-OPTIMIZER-v1.1.0.unitypackage)

## Get started

1. Import the `.unitypackage` in Unity through **Assets → Import Package → Custom Package**. For a clean upgrade from v1.0.1, remove the previous `Assets/FreeAvatarOptimizer` tool folder before importing.
2. Open **Tools → FREE AVATAR OPTIMIZER** and drop the avatar root into the window.
3. Leave **Require one mesh and one master material** checked to combine all eligible parts. Turn it off to choose individual meshes and optimize compatible groups.
4. Click **Optimize**. Find the prefab and atlases in **Assets/Free Avatar Optimizer Output**. **Add clone to scene** is checked by default. The Scene view can hide the overlapping original without changing GameObject activation.

![The optimizer window with the master atlas and scene clone controls](docs/screenshots/optimizer-settings.png)

The synthetic demo combined 33 renderers and five materials into one skinned renderer with one material slot.

![The optimizer showing the one-renderer, one-material demo result](docs/screenshots/optimizer-window.png)

## What the master atlas supports

- With eligible inputs, the default setting produces one mesh and one material slot. If the input has a compatible skinned renderer, it uses a skinned mesh for the result.
- Compatible opaque materials use the source shader. Supported mixed or transparent materials can use an unlit atlas, which can change lighting, outlines, and other shader effects. Generated atlas textures are saved as PNGs.
- Inactive outfit objects, animated visibility, and other protected renderers can block the single-mesh build. Use compatible groups for those parts, or use [v1.0.1](https://github.com/bingbongs/free-avatar-optimizer/releases/tag/v1.0.1) for its native Poiyomi and lilToon outfit support.
- The master build removes coincident faces based on geometry. Inspect the clone if it uses layered surfaces that share the same positions.

The editor tool works in Unity 2022.3.22f1. VRChat SDK, Modular Avatar, and VRCFury are optional. Their protected renderers can affect whether a one-mesh build is possible.

## Credits and license

Rider ([Rider-UwU-Black](https://github.com/Rider-UwU-Black)) built the master atlas version now on `main`, including the mixed-material merge, PNG atlas output, and Scene view isolation. [Rider’s original Unity package release](https://github.com/Rider-UwU-Black/free-er-avatar-optimizer/releases/tag/tah)

The editor source is in [Assets/FreeAvatarOptimizer](Assets/FreeAvatarOptimizer). To install from source, copy that folder and its `.meta` file into your Unity project’s Assets folder.

[MIT license](LICENSE)
