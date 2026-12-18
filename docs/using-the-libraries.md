# Using the libraries from another application

The layer and `nvhdr` are hosts over libraries, and each level of them can be used alone.
All are `net11.0`, trim- and NativeAOT-compatible, and Linux x64 at run time. Nothing is on NuGet
yet: reference the projects (a git submodule and `ProjectReference`s do). The licence is the GPL,
version 3 or later, so an application that links them is distributed under it too. They need
[nv-vk-common](https://github.com/adds39939/nv-vk-common), which is a submodule of this repository: clone it
with `--recurse-submodules`. Vortice.Vulkan and Hexa.NET.ImGui come with it, at the versions it names.

| Level | Project | For | Brings |
| --- | --- | --- | --- |
| 1 | `NvHdrVk.Vfx` (with `NvHdrVk.Cuda`, `NvHdrVk.Core`) | an application that already has frames in CUDA memory | TrueHDR itself: CUDA pointers in, CUDA pointers out |
| 2 | `NvHdrVk.Pipeline` (with `NvHdrVk.Vulkan`, `NvHdrVk.Core`) | any Vulkan application | SDR `VkImage`s converted into HDR10 `VkImage`s by TrueHDR as a table, or shown inside HDR as SDR without one |
| 3 | `NvHdrVk.Overlay` (with `NvHdrVk.Vulkan`, `NvHdrVk.Core`) | an application that wants the menu | the settings menu, drawn into the caller's images from the caller's input |

`NvHdrVk.Core` has no native dependency: the settings (`HdrSettings`, ranges in `HdrLimits`), the
settings file and per-game profiles, and the colour maths the tests check everything against.

## Level 1: TrueHDR on CUDA memory

Needs NVIDIA's VFX SDK with the TrueHDR feature on the machine (`nvhdr install` from a
release, or `scripts/fetch-sdk.sh` into `lib/`), an NVIDIA GPU and `libcuda`. The SDK is loaded by absolute path
from where it is found; no `LD_LIBRARY_PATH` is needed.

```csharp
using NvHdrVk.Core.Conversion;
using NvHdrVk.Core.Settings;
using NvHdrVk.Cuda;
using NvHdrVk.Vfx;

// Looked for in NV_HDR_VK_SDK, in a checkout's lib/ above the program, and in NVIDIA's /usr/local/VideoFX. To have
// the 'sdk.path' setting and 'nvhdr install's copy looked in too, pass the setting's value and the directory of the
// copy: TryLoad(out reason, SettingsStore.Load(paths.SettingsFile).File.Sdk.Path, paths.InstalledSdkDirectory),
// with paths from SettingsPaths in NvHdrVk.Core.
if (!VfxSdk.TryLoad(out var reason))
{
    Console.Error.WriteLine(reason);          // a sentence: what is missing and where it was looked for
    return;
}

using var context = CudaContext.RetainPrimary();
context.EnsureCurrent();
using var stream = CudaStream.Create(context);

// Your own device memory, described: RGBA8 in, A2B10G10R10 (BT.2020 PQ) out, the same size.
var input = new CudaImage(inAddress, width, height, inPitch, PixelFormat.Rgba8Unorm, inBytes);
var output = new CudaImage(outAddress, width, height, outPitch, PixelFormat.A2B10G10R10Unorm, outBytes);

var settings = HdrSettings.Default with { PeakNits = 800, MiddleGrey = 50 };
using var effect = TrueHdrEffect.Load(stream, input, output, settings);   // slow: not on a frame loop

// Per frame: returns at once, allocates nothing; the work is on the stream.
effect.Apply(settings);                       // only what changed is handed to the SDK
effect.Enqueue(input, output);
```

- `Load` and `Dispose` wait for everything queued in the whole CUDA context. `Enqueue` and `Apply`
  do not wait. `Convert` is `Enqueue` that waits for the picture, for tools.
- The stream must be a blocking one (`nonBlocking: false`). The thread's current CUDA context is
  left as it was found.
- BGRA input is refused by the SDK.
- The effect writes nothing above 1,000 nits. For a higher peak it is given 1,000 and a middle grey
  lower in proportion, and its picture is to be multiplied by `TrueHdrScale.Of(settings).Gain` in
  linear light. `TrueHdrTable` and `TrueHdrPictureConverter` do that; with `TrueHdrEffect` alone it
  is yours to do.
- With SDK 1.3.0 the conversion depends only on each pixel's colour and the settings.
  `TrueHdrTable.Build(context, settings, table)` fills all 16.7 million colours once
  (64 MiB as `uint`s, entry `TrueHdrTable.IndexOf(r, g, b)`), which is how level 2 uses TrueHDR
  without running it per frame.
- `TrueHdrPictureConverter` is the short way for pictures in host memory (`nvhdr convert` uses it).
- Failures are `VfxException` (the SDK refused, with its message) and `VfxUnavailableException`
  (not loaded). An effect that failed in a run says so in `IsFaulted` and must be replaced.

## Level 2: Vulkan images in, HDR10 images out

No SDK and no CUDA are needed here: the table is filled at level 1, or read from a file, and the
pass that looks it up runs on any vendor's GPU. Every
Vulkan call goes through a dispatch table made from a `vkGetDeviceProcAddr`, never through the
loader's global entry points, so the same code works in an application and inside a layer.

```csharp
using NvHdrVk.Core.Conversion;
using NvHdrVk.Core.Settings;
using NvHdrVk.Pipeline;
using NvHdrVk.Vulkan;
using NvVkCommon.Vulkan.Dispatch;
using Vortice.Vulkan;

// Your device, wrapped. The wrapper owns nothing.
var library = VulkanLibrary.TryLoad()!;
InstanceDispatch instance = library.Instance(vkInstance);
DeviceDispatch dispatch = VulkanLibrary.Device(instance, vkDevice);
VkPhysicalDeviceMemoryProperties memory;
instance.GetPhysicalDeviceMemoryProperties(physicalDevice, &memory);
var device = new ChainDevice(vkDevice, dispatch, memory);

var pipeline = new HdrPipeline(device, default);   // options are for layers only

// One binding per set of images: N SDR sources and N HDR10 targets of the same size.
var info = new SwapchainBindingInfo(
    width, height,
    PixelFormat.Bgra8Unorm,                        // RGBA or BGRA, 8 bits (UNORM or sRGB) or 10
    VkImageLayout.ColorAttachmentOptimal,          // the layout you leave a source in
    VkFormat.A2B10G10R10UnormPack32,
    VkImageLayout.PresentSrcKHR,                   // the layout a target is left in
    CanCapture: false);
using var binding = pipeline.Bind(info, sources, targets, [queueFamily], HdrSettings.Default);

// Per frame, on the thread that owns the queue: submits and returns; allocates nothing.
VkSemaphore rendered = /* signalled when the source is drawn */;
var result = binding.Convert(queue, queueFamily, imageIndex, 1, &rendered, capture: false, out var done);
// 'done' is signalled when target[imageIndex] holds the HDR10 picture: wait on it in vkQueuePresentKHR.

binding.Apply(newSettings);                        // between frames, when the settings change
```

- The sources need `SAMPLED` usage and the targets `COLOR_ATTACHMENT`; an sRGB source must be a
  mutable-format image whose UNORM sibling can be viewed (the pipeline reads the stored values).
  The targets are yours: for a display, a swapchain created as `A2B10G10R10_UNORM_PACK32` with
  `VK_COLOR_SPACE_HDR10_ST2084_EXT`, and `Hdr10Metadata` in `NvHdrVk.Core` gives what to state in
  `vkSetHdrMetadataEXT`.
- Without a table, or with `HdrSettings.Enabled` off, the binding places the SDR picture inside
  HDR unchanged: white at `PaperWhiteNits`, decoded as `SdrTransfer` says. `CompareMode` shows that
  picture on the left and the table's on the right.
- **TrueHDR as a table.** Fill a `LookupTable` and hand it to the binding; frames are then looked
  up in it, bit for bit what the effect gives:

  ```csharp
  using var upload = TableUpload.Create(pipeline, queueFamily);
  table.CopyTo(MemoryMarshal.Cast<byte, uint>(upload.Staging));   // from TrueHdrTable.Build, or a cached file
  upload.Record();
  upload.Submit(queue);
  // later, when upload.IsDone():
  LookupTable lookup = upload.Finish();          // yours to dispose, once binding no longer uses it
  while (!binding.TrySetTable(lookup)) { /* ask again at the next frame */ }
  ```

  The table is 64 MiB of GPU memory and is shared by every binding on the device. Building it
  needs level 1 in some process, not necessarily this one: the layer has `nvhdr build-table` do it
  and reads the file (`TrueHdrTableFile` in `NvHdrVk.Core`), which keeps NVIDIA's libraries out of
  the game.
- Something drawn over the converted frame in the same submission (a menu) is an `IFrameOverlay`
  passed to the longer `Convert`. `OverlayBinding`, in nv-vk-common, does the same for images that are not
  converted.
- Before destroying the images: `binding.WaitIdle(timeoutNs)`, then `Dispose`. Failures in `Bind`
  are `VulkanException` or `ArgumentException` and leave nothing behind; `Convert` returns the
  `VkResult` and has then submitted nothing.

## Level 3: the menu

The menu's model (`HdrMenu`: which settings exist, their ranges, the status it shows) knows
nothing of the toolkit. What shows it is nv-vk-common's, and shows any menu that is made of the same
parts, such as one of your own: `ImGuiMenu` turns a model and a frame's input into Dear ImGui draw
data, and `MenuRenderer` draws that into `VkImage`s in the picture's own encoding, so the menu's white
is a stated number of nits in an HDR10 picture. Dear ImGui's native library (`cimgui.so`, from the
Hexa.NET.ImGui package) is loaded by path.

```csharp
using NvHdrVk.Overlay;
using NvVkCommon.Overlay;

if (!ImGuiLibrary.TryLoad(pathToCimgui, out var problem)) { /* no menu; say why */ }

using var menu = ImGuiMenu.Create();               // the embedded font; or Create(yourTtfBytes)
var target = new MenuTarget(width, height, VkFormat.A2B10G10R10UnormPack32, images,
    VkImageLayout.PresentSrcKHR, MenuEncoding.Hdr10);   // or ScRgb for half floats, SrgbEncoded / SrgbFormat for SDR
using var renderer = MenuRenderer.Create(device, target);

var model = new HdrMenu { Hdr = settings };
menu.Opened();

// Per frame: allocates nothing on the managed heap.
model.Status = new MenuStatus { Width = width, Height = height, Converting = true };
var input = new MenuInput
{
    Width = width, Height = height, Seconds = secondsSinceLastFrame,
    Held = held, Pressed = pressedThisFrame,       // MenuKeys: Up, Down, Left, Right, Press, Next, ...
    HasPointer = true, PointerX = x, PointerY = y, Buttons = buttons,
};
menu.Frame(model, input);
if (renderer.Record(commandBuffer, imageIndex, menu.DrawData, model.WhiteNits))
{
    // the command buffer (begun by you) now holds the menu's render pass: end and submit it
}

settings = model.Hdr;                              // what the sliders made of it
var asked = model.Requests;                        // MenuRequests: the buttons pressed (save, reset, close)
model.Requests = MenuRequests.None;
```

- The image must be in `MenuTarget.Layout` when the commands run and is left in it. What was
  recorded for the same image the time before must have finished executing (the fence or the
  present of that image says so); `IFrameOverlay` at level 2 arranges exactly that.
- Input is whatever the application has: translate its key and pointer events into `MenuKeys` and
  `MenuButtons`. `NvVkCommon.Input` is how the layer gets them without owning a window (a Wayland
  listener on the game's connection; on X11, the keyboard and pointer asked for over a connection
  of its own); an application with its own event loop does not need it.
- The Calibrate page draws its patterns through the same draw data. `model.Display` (a
  `DisplayLuminance`: the display's peak and the luminance it shows a picture's 203 nits at) makes
  it state what the desktop says; `model.Showing` tells the application which pattern is up, so
  that it can state the pattern's luminance in the swapchain's metadata as the layer does.
- One menu and one renderer per target; the toolkit is used from one thread at a time.

## What the libraries never do

The three levels start no thread, install no signal handler, write nothing to stdout, change no
environment variable and read no settings file unless asked (`SettingsStore`). The one thing in
`NvHdrVk.Core` that starts threads is a tool's: `ControlSockets.Running`, which asks every running
game for its status at once, for `nvhdr ctl list`. What runs per frame allocates
nothing on the managed heap, and the tests assert it. Errors on a frame's path are return values,
not exceptions.
