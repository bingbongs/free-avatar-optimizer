# FREE AVATAR OPTIMIZER

A Unity editor tool for cloning an avatar, combining selected meshes, and packing compatible textures into atlases. When the selected parts support a single slot, the optimizer automatically uses a shader from the source avatar for the combined atlas.

[Download the Unity package](https://github.com/bingbongs/free-avatar-optimizer/releases/download/v1.0.1/FREE-AVATAR-OPTIMIZER-v1.0.1.unitypackage)

## Get started

1. Open your Unity project. Double-click the downloaded .unitypackage or import it through **Assets → Import Package → Custom Package**.
2. Open **Tools → FREE AVATAR OPTIMIZER** and drop the avatar root from the Hierarchy into the window.
3. Check the meshes you want to optimize. Leave any parts you want to isolate unchecked.
4. Click **Optimize selected**. Find the prefab and generated assets in **Assets/Free Avatar Optimizer Output**. With **Add clone to scene** checked, a separate clone also appears in the Hierarchy.

![The optimizer window showing the mesh selection and Add clone to scene setting](docs/screenshots/optimizer-window.png)

## What it preserves

- Skinned meshes keep their bone weights and blend shapes. Compatible static pieces can join a skinned mesh and still follow their original attachment transforms.
- Compatible Poiyomi and lilToon avatars can automatically combine into one skinned mesh and one material. The atlas uses an existing source shader, and the merged surfaces share its global lighting and rendering settings.
- Bones, PhysBones, the avatar descriptor, and build-tool components stay on the clone. Supported outfit visibility uses native UV discard controls in the source shader. Other animated or protected renderers can stay separate.
- Transparent sorting, cloth, layered materials, and some custom shader effects can limit the merge. Check **Build details** for the reason a part stayed separate.

A compatible avatar can use a single renderer and material slot. Different shaders or material settings can still require separate slots. The original avatar and assets stay intact.

## Demo

The demo robot went from **33 renderers and 33 material slots to one of each**, with the same geometry and Unity Standard shader.

![Before-and-after screenshots of the synthetic robot with matching appearance](docs/screenshots/before-after.png)

Tested with Unity 2022.3.22f1. The optimizer is editor-only. VRChat SDK, Modular Avatar, and VRCFury are optional and remain managed by your project.

## Source and license

The editor source is in [Assets/FreeAvatarOptimizer](Assets/FreeAvatarOptimizer). To install from source, copy that folder and its .meta file into your Unity project’s Assets folder.

[MIT license](LICENSE)
