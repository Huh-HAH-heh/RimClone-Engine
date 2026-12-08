# RimClone Engine

The first standalone application built on BRUTAL.

## First prototype

- GLFW window (1280x720, fixed size for the first swapchain prototype)
- Vulkan 1.3 initialization and swapchain
- A perspective-projected 3D triangle with interactive rotation
- Dear ImGui settings panel rendered into the same Vulkan render pass
- Mouse controls: RMB + drag rotates the triangle, wheel changes camera distance
- Settings controls: rotation, camera distance, auto-rotation
- ESC toggles the settings panel

## Requirements

- .NET 10 SDK
- Windows x64 (initial target)
- Vulkan 1.3-capable GPU and current graphics drivers

The BRUTAL NuGet versions in the project match the package versions used by the checked-in BRUTAL samples.

## Run

From the repository root:

~~~powershell
dotnet run --project .\RimClone.Engine\RimClone.Engine.csproj -c Release
~~~

## Notes

The first version deliberately keeps the window non-resizable to avoid introducing swapchain recreation before the initial Vulkan/UI path is verified. The triangle has 3D vertex positions and a perspective projection; its Y rotation is controlled by the settings panel and RMB dragging.

The next graphics milestone is resize-safe swapchain recreation, followed by a depth attachment and a basic 3D camera before terrain integration.
