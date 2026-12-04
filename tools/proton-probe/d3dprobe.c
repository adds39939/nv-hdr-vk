// A small Windows program for the question "what does the layer see of a Direct3D game under Proton?".
//
// It opens a window and presents frames with Direct3D 9, 11 or 12, which under Proton are DXVK (9 to 11) and
// VKD3D-Proton (12) on Vulkan: their swapchains, their formats, their queues and their way of presenting are what a
// real game's would be. Each frame is a flat colour that changes, so that a frame the layer writes to files can be
// told from the next.
//
// Build: tools/proton-probe/build.sh    Run: proton run d3dprobe.exe <9|11|12> [frames] [width height]
// With a fourth argument "srgb" the back buffer is an sRGB format (11 only), with "10bit" a 10-bit one (11, 12);
// Direct3D 9 takes no notice of it.
// The exit code is 0 when every frame was presented, or the window was closed before that; 1 when a call failed.
#define WIN32_LEAN_AND_MEAN
#define COBJMACROS
#define CINTERFACE
#define WIDL_C_INLINE_WRAPPERS
#include <windows.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#include <d3d9.h>
#include <d3d11.h>
#include <d3d12.h>
#include <dxgi1_4.h>

#define FAIL(...) do { printf("FAIL: "); printf(__VA_ARGS__); printf("\n"); fflush(stdout); return 1; } while (0)
#define CHECK(call) do { HRESULT hr_ = (call); if (FAILED(hr_)) FAIL("%s: 0x%08lx", #call, (unsigned long)hr_); } while (0)

static LRESULT CALLBACK window_proc(HWND window, UINT message, WPARAM w, LPARAM l)
{
    if (message == WM_CLOSE) { PostQuitMessage(0); return 0; }
    return DefWindowProcA(window, message, w, l);
}

static int pump(void)
{
    MSG message;
    while (PeekMessageA(&message, NULL, 0, 0, PM_REMOVE))
    {
        if (message.message == WM_QUIT) return 0;
        TranslateMessage(&message);
        DispatchMessageA(&message);
    }
    return 1;
}

// A grey that rises and falls, and a tint that goes round: never the same two frames running.
static void colour_of(int frame, float *rgba)
{
    float level = (float)(frame % 120) / 119.0f;
    rgba[0] = level;
    rgba[1] = (frame / 120) % 2 ? level : level * 0.5f;
    rgba[2] = (frame / 240) % 2 ? level : level * 0.25f;
    rgba[3] = 1.0f;
}

static int run_d3d9(HWND window, int frames, int width, int height, const char *variant)
{
    (void)variant;
    IDirect3D9 *d3d = Direct3DCreate9(D3D_SDK_VERSION);
    if (d3d == NULL) FAIL("Direct3DCreate9");
    D3DPRESENT_PARAMETERS parameters = { .BackBufferWidth = (UINT)width, .BackBufferHeight = (UINT)height, .BackBufferFormat = D3DFMT_X8R8G8B8,
        .BackBufferCount = 1, .SwapEffect = D3DSWAPEFFECT_DISCARD, .hDeviceWindow = window, .Windowed = TRUE,
        .PresentationInterval = D3DPRESENT_INTERVAL_ONE };
    IDirect3DDevice9 *device = NULL;
    CHECK(IDirect3D9_CreateDevice(d3d, D3DADAPTER_DEFAULT, D3DDEVTYPE_HAL, window, D3DCREATE_HARDWARE_VERTEXPROCESSING, &parameters, &device));
    for (int frame = 0; frame < frames && pump(); frame++)
    {
        float c[4];
        colour_of(frame, c);
        CHECK(IDirect3DDevice9_Clear(device, 0, NULL, D3DCLEAR_TARGET, D3DCOLOR_COLORVALUE(c[0], c[1], c[2], 1.0f), 1.0f, 0));
        CHECK(IDirect3DDevice9_BeginScene(device));
        CHECK(IDirect3DDevice9_EndScene(device));
        CHECK(IDirect3DDevice9_Present(device, NULL, NULL, NULL, NULL));
    }
    IDirect3DDevice9_Release(device);
    IDirect3D9_Release(d3d);
    return 0;
}

static int run_d3d11(HWND window, int frames, int width, int height, const char *variant)
{
    DXGI_FORMAT format = strcmp(variant, "srgb") == 0 ? DXGI_FORMAT_R8G8B8A8_UNORM_SRGB
        : strcmp(variant, "10bit") == 0 ? DXGI_FORMAT_R10G10B10A2_UNORM : DXGI_FORMAT_R8G8B8A8_UNORM;
    DXGI_SWAP_CHAIN_DESC description = { .BufferDesc = { .Width = (UINT)width, .Height = (UINT)height, .Format = format },
        .SampleDesc = { .Count = 1 }, .BufferUsage = DXGI_USAGE_RENDER_TARGET_OUTPUT, .BufferCount = 2, .OutputWindow = window,
        .Windowed = TRUE, .SwapEffect = DXGI_SWAP_EFFECT_FLIP_DISCARD };
    IDXGISwapChain *swapchain = NULL;
    ID3D11Device *device = NULL;
    ID3D11DeviceContext *context = NULL;
    CHECK(D3D11CreateDeviceAndSwapChain(NULL, D3D_DRIVER_TYPE_HARDWARE, NULL, 0, NULL, 0, D3D11_SDK_VERSION, &description, &swapchain, &device, NULL, &context));
    for (int frame = 0; frame < frames && pump(); frame++)
    {
        // The flip model hands out a different buffer each frame: its view is made anew, as games that follow the
        // documentation do.
        ID3D11Texture2D *buffer = NULL;
        ID3D11RenderTargetView *view = NULL;
        CHECK(IDXGISwapChain_GetBuffer(swapchain, 0, &IID_ID3D11Texture2D, (void **)&buffer));
        CHECK(ID3D11Device_CreateRenderTargetView(device, (ID3D11Resource *)buffer, NULL, &view));
        float c[4];
        colour_of(frame, c);
        ID3D11DeviceContext_ClearRenderTargetView(context, view, c);
        ID3D11RenderTargetView_Release(view);
        ID3D11Texture2D_Release(buffer);
        CHECK(IDXGISwapChain_Present(swapchain, 1, 0));
    }
    IDXGISwapChain_Release(swapchain);
    ID3D11DeviceContext_Release(context);
    ID3D11Device_Release(device);
    return 0;
}

static int run_d3d12(HWND window, int frames, int width, int height, const char *variant)
{
    enum { Buffers = 3 };
    DXGI_FORMAT format = strcmp(variant, "10bit") == 0 ? DXGI_FORMAT_R10G10B10A2_UNORM : DXGI_FORMAT_R8G8B8A8_UNORM;
    IDXGIFactory4 *factory = NULL;
    CHECK(CreateDXGIFactory1(&IID_IDXGIFactory4, (void **)&factory));
    ID3D12Device *device = NULL;
    CHECK(D3D12CreateDevice(NULL, D3D_FEATURE_LEVEL_11_0, &IID_ID3D12Device, (void **)&device));
    D3D12_COMMAND_QUEUE_DESC queue_description = { .Type = D3D12_COMMAND_LIST_TYPE_DIRECT };
    ID3D12CommandQueue *queue = NULL;
    CHECK(ID3D12Device_CreateCommandQueue(device, &queue_description, &IID_ID3D12CommandQueue, (void **)&queue));
    DXGI_SWAP_CHAIN_DESC1 description = { .Width = (UINT)width, .Height = (UINT)height, .Format = format, .SampleDesc = { .Count = 1 },
        .BufferUsage = DXGI_USAGE_RENDER_TARGET_OUTPUT, .BufferCount = Buffers, .SwapEffect = DXGI_SWAP_EFFECT_FLIP_DISCARD };
    IDXGISwapChain1 *first = NULL;
    CHECK(IDXGIFactory4_CreateSwapChainForHwnd(factory, (IUnknown *)queue, window, &description, NULL, NULL, &first));
    IDXGISwapChain3 *swapchain = NULL;
    CHECK(IDXGISwapChain1_QueryInterface(first, &IID_IDXGISwapChain3, (void **)&swapchain));
    IDXGISwapChain1_Release(first);

    D3D12_DESCRIPTOR_HEAP_DESC heap_description = { .Type = D3D12_DESCRIPTOR_HEAP_TYPE_RTV, .NumDescriptors = Buffers };
    ID3D12DescriptorHeap *heap = NULL;
    CHECK(ID3D12Device_CreateDescriptorHeap(device, &heap_description, &IID_ID3D12DescriptorHeap, (void **)&heap));
    UINT step = ID3D12Device_GetDescriptorHandleIncrementSize(device, D3D12_DESCRIPTOR_HEAP_TYPE_RTV);
    D3D12_CPU_DESCRIPTOR_HANDLE start;
    start = ID3D12DescriptorHeap_GetCPUDescriptorHandleForHeapStart(heap);
    ID3D12Resource *buffers[Buffers];
    for (UINT i = 0; i < Buffers; i++)
    {
        CHECK(IDXGISwapChain3_GetBuffer(swapchain, i, &IID_ID3D12Resource, (void **)&buffers[i]));
        D3D12_CPU_DESCRIPTOR_HANDLE handle = { start.ptr + (SIZE_T)i * step };
        ID3D12Device_CreateRenderTargetView(device, buffers[i], NULL, handle);
    }

    ID3D12CommandAllocator *allocator = NULL;
    CHECK(ID3D12Device_CreateCommandAllocator(device, D3D12_COMMAND_LIST_TYPE_DIRECT, &IID_ID3D12CommandAllocator, (void **)&allocator));
    ID3D12GraphicsCommandList *list = NULL;
    CHECK(ID3D12Device_CreateCommandList(device, 0, D3D12_COMMAND_LIST_TYPE_DIRECT, allocator, NULL, &IID_ID3D12GraphicsCommandList, (void **)&list));
    CHECK(ID3D12GraphicsCommandList_Close(list));
    ID3D12Fence *fence = NULL;
    CHECK(ID3D12Device_CreateFence(device, 0, D3D12_FENCE_FLAG_NONE, &IID_ID3D12Fence, (void **)&fence));
    HANDLE reached = CreateEventA(NULL, FALSE, FALSE, NULL);
    UINT64 fence_value = 0;

    for (int frame = 0; frame < frames && pump(); frame++)
    {
        UINT index = IDXGISwapChain3_GetCurrentBackBufferIndex(swapchain);
        CHECK(ID3D12CommandAllocator_Reset(allocator));
        CHECK(ID3D12GraphicsCommandList_Reset(list, allocator, NULL));
        D3D12_RESOURCE_BARRIER barrier = { .Type = D3D12_RESOURCE_BARRIER_TYPE_TRANSITION,
            .Transition = { .pResource = buffers[index], .Subresource = D3D12_RESOURCE_BARRIER_ALL_SUBRESOURCES,
                .StateBefore = D3D12_RESOURCE_STATE_PRESENT, .StateAfter = D3D12_RESOURCE_STATE_RENDER_TARGET } };
        ID3D12GraphicsCommandList_ResourceBarrier(list, 1, &barrier);
        D3D12_CPU_DESCRIPTOR_HANDLE handle = { start.ptr + (SIZE_T)index * step };
        float c[4];
        colour_of(frame, c);
        ID3D12GraphicsCommandList_ClearRenderTargetView(list, handle, c, 0, NULL);
        barrier.Transition.StateBefore = D3D12_RESOURCE_STATE_RENDER_TARGET;
        barrier.Transition.StateAfter = D3D12_RESOURCE_STATE_PRESENT;
        ID3D12GraphicsCommandList_ResourceBarrier(list, 1, &barrier);
        CHECK(ID3D12GraphicsCommandList_Close(list));
        ID3D12CommandList *lists[] = { (ID3D12CommandList *)list };
        ID3D12CommandQueue_ExecuteCommandLists(queue, 1, lists);
        CHECK(IDXGISwapChain3_Present(swapchain, 1, 0));

        // The frame is waited for before the next: one allocator, as the simplest samples have.
        CHECK(ID3D12CommandQueue_Signal(queue, fence, ++fence_value));
        if (ID3D12Fence_GetCompletedValue(fence) < fence_value)
        {
            CHECK(ID3D12Fence_SetEventOnCompletion(fence, fence_value, reached));
            WaitForSingleObject(reached, INFINITE);
        }
    }

    for (UINT i = 0; i < Buffers; i++) ID3D12Resource_Release(buffers[i]);
    ID3D12Fence_Release(fence);
    ID3D12GraphicsCommandList_Release(list);
    ID3D12CommandAllocator_Release(allocator);
    ID3D12DescriptorHeap_Release(heap);
    IDXGISwapChain3_Release(swapchain);
    ID3D12CommandQueue_Release(queue);
    ID3D12Device_Release(device);
    IDXGIFactory4_Release(factory);
    CloseHandle(reached);
    return 0;
}

int main(int argc, char **argv)
{
    int api = argc > 1 ? atoi(argv[1]) : 11;
    int frames = argc > 2 ? atoi(argv[2]) : 300;
    int width = argc > 4 ? atoi(argv[3]) : 1280;
    int height = argc > 4 ? atoi(argv[4]) : 720;
    const char *variant = argc > 5 ? argv[5] : "";

    WNDCLASSA window_class = { .lpfnWndProc = window_proc, .hInstance = GetModuleHandleA(NULL), .lpszClassName = "nvhdr-d3dprobe",
        .hCursor = LoadCursorA(NULL, (LPCSTR)IDC_ARROW) };
    if (!RegisterClassA(&window_class)) FAIL("RegisterClass");
    RECT area = { 0, 0, width, height };
    AdjustWindowRect(&area, WS_OVERLAPPEDWINDOW, FALSE);
    HWND window = CreateWindowA("nvhdr-d3dprobe", "nvhdr d3dprobe", WS_OVERLAPPEDWINDOW | WS_VISIBLE, CW_USEDEFAULT, CW_USEDEFAULT,
        area.right - area.left, area.bottom - area.top, NULL, NULL, window_class.hInstance, NULL);
    if (window == NULL) FAIL("CreateWindow");

    int result = api == 9 ? run_d3d9(window, frames, width, height, variant)
        : api == 11 ? run_d3d11(window, frames, width, height, variant)
        : api == 12 ? run_d3d12(window, frames, width, height, variant)
        : 2;
    DestroyWindow(window);
    printf("api=%d frames=%d result=%d\n", api, frames, result);
    fflush(stdout);
    return result;
}
