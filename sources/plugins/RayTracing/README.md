# Hardware ray tracing for Stride (preview)

> [!WARNING]
> This is an **unofficial, experimental** version of Stride in a personal fork. It is not made, reviewed or supported by the
> Stride project. APIs and assets can change at any time. Don't use it for a game you want to ship, and report problems in
> this fork, not to Stride.

`Stride.RayTracing` lights a scene with dynamic diffuse global illumination: light bounces off walls, floors and moving objects,
without baking. It can also trace the shadows of direct lights.

| Off | On |
|---|---|
| ![The scene with direct light only: shadows are nearly black](images/gi-off.png) | ![The same scene with global illumination: shadows and side walls are lit by bounced light](images/gi-on.png) |

| Indirect light alone | The surfels that store it |
|---|---|
| ![Indirect diffuse light without materials](images/indirect-diffuse.png) | ![Debug view with one color per surfel](images/surfels.png) |

It is not on NuGet, because it needs changes in the engine itself that the official Stride doesn't have. To try it, build this
branch.

## What you need

- A GPU and driver with hardware ray tracing for Vulkan (`VK_KHR_acceleration_structure` and `VK_KHR_ray_query`).
- [Git](https://git-scm.com) with [Git LFS](https://git-lfs.com), and the [.NET 10 SDK](https://dotnet.microsoft.com/download/dotnet/10.0).
- About 8 GB of free disk space.
- Linux: `clang` and `lld`. Windows: the tools in Stride's [build guide](../../../docs/build/README.md).

| Platform | State |
|---|---|
| Linux, Vulkan | Tested on an RTX 3070 |
| Windows, Vulkan | The viewer runs on Linux through a compatibility layer; not tested on a real Windows yet |
| Windows, Direct3D 12 | Experimental, tested the same way; it also needs the DirectX Shader Compiler |
| Direct3D 11, macOS, mobile | No ray tracing; the plugin turns itself off |

## Try the viewer

The viewer opens a test scene that you can walk through.

```bash
git lfs install
git clone --branch feature/raytracing <address of this repository>
cd stride
```

Linux:

```bash
dotnet run --project sources/plugins/RayTracing/Stride.RayTracing.Tests -p:RayTracingViewer=true -p:StridePlatforms=Linux -p:StrideGraphicsApis=Vulkan -p:StrideTestRuntimeIdentifier=linux-x64
```

Windows:

```powershell
dotnet run --project sources/plugins/RayTracing/Stride.RayTracing.Tests -p:RayTracingViewer=true -p:StridePlatforms=Windows -p:StrideGraphicsApis=Vulkan -p:StrideTestGraphicsApis=Vulkan -p:StrideTestRuntimeIdentifier=win-x64
```

The first start downloads packages and builds the engine, which takes a few minutes. The viewer uses the GPU; on one without
hardware ray tracing it prints the reason and quits.

| Key | Action |
|---|---|
| Mouse, W A S D | Look and walk, Shift runs |
| F | Fly instead of walk: E and Q go up and down, the right mouse button looks around |
| G | Global illumination on or off |
| P | Surfels on or off (only the probes remain) |
| R | Shadows from rays or from shadow maps |
| V, B | Next or previous debug view |
| X | Automatic or fixed exposure |
| Space | Stop the moving objects |
| F11, F12 | Full screen, screenshot into the current folder |
| Esc | Quit |

## Use it in a game

These steps need the Game Studio of this branch, built with Vulkan as in the [build guide](../../../docs/build/README.md).
They are not tested from start to end yet: the viewer is the safer way to get an impression.

1. Set the graphics API of the game to Vulkan and add the package `Stride.RayTracing` to its dependencies.
2. Add the asset *Miscellaneous > Graphics compositor (Ray Tracing)* and select it in the game settings.
3. Add an entity with a light component of the type *Surfel GI*.

The renderer in the compositor has the settings: *Surfel GI* with the quality presets Low, Medium and High, and *Ray-traced
shadows*, which are off by default. The component *Ray tracing model settings* leaves a model out, gives it a simpler proxy, or
turns on cutouts for leaves and fences.

## Known limits

- Diffuse light only: no ray-traced reflections.
- Traced shadows are hard.
- Hits read the color and emissive textures of standard materials. Complex material graphs fall back to an average color.
- The Medium preset takes about 2.6 to 3.2 ms per frame at 2560×1440 on an RTX 3070, and 121 MB of memory.

## License

MIT, like Stride: see [LICENSE.md](../../../LICENSE.md).
