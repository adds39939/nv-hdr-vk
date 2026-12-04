// A minimal Vulkan layer to sit above nv-hdr-vk in a test: it does what vkBasalt, RTSS and everything built on the
// Khronos sample layer do, which is to ask the next link for vkCreateDevice with a NULL instance. The loader's own end
// of the chain answers that on purpose, so a layer in the middle has to answer it too. It changes nothing else.
// Built by build.sh into artifacts/layer-harness/libVkLayer_above.so; enabled with NV_HDR_VK_TEST_ABOVE=1.

#define _GNU_SOURCE
#include <dlfcn.h>
#include <stdio.h>
#include <string.h>

#include <vulkan/vulkan.h>
#include <vulkan/vk_layer.h>

static PFN_vkGetInstanceProcAddr next_get_instance_proc_addr;
static PFN_vkGetDeviceProcAddr next_get_device_proc_addr;

static VKAPI_ATTR VkResult VKAPI_CALL above_CreateInstance(const VkInstanceCreateInfo *info, const VkAllocationCallbacks *allocator, VkInstance *out)
{
    VkLayerInstanceCreateInfo *link = (VkLayerInstanceCreateInfo *)info->pNext;
    while (link != NULL && (link->sType != VK_STRUCTURE_TYPE_LOADER_INSTANCE_CREATE_INFO || link->function != VK_LAYER_LINK_INFO)) link = (VkLayerInstanceCreateInfo *)link->pNext;
    if (link == NULL) return VK_ERROR_INITIALIZATION_FAILED;
    PFN_vkGetInstanceProcAddr next = link->u.pLayerInfo->pfnNextGetInstanceProcAddr;
    link->u.pLayerInfo = link->u.pLayerInfo->pNext;
    PFN_vkCreateInstance create = (PFN_vkCreateInstance)next(VK_NULL_HANDLE, "vkCreateInstance");
    if (create == NULL) return VK_ERROR_INITIALIZATION_FAILED;
    VkResult result = create(info, allocator, out);
    if (result == VK_SUCCESS) next_get_instance_proc_addr = next;
    return result;
}

static VKAPI_ATTR VkResult VKAPI_CALL above_CreateDevice(VkPhysicalDevice physical, const VkDeviceCreateInfo *info, const VkAllocationCallbacks *allocator, VkDevice *out)
{
    VkLayerDeviceCreateInfo *link = (VkLayerDeviceCreateInfo *)info->pNext;
    while (link != NULL && (link->sType != VK_STRUCTURE_TYPE_LOADER_DEVICE_CREATE_INFO || link->function != VK_LAYER_LINK_INFO)) link = (VkLayerDeviceCreateInfo *)link->pNext;
    if (link == NULL) return VK_ERROR_INITIALIZATION_FAILED;
    PFN_vkGetInstanceProcAddr next = link->u.pLayerInfo->pfnNextGetInstanceProcAddr;
    PFN_vkGetDeviceProcAddr next_device = link->u.pLayerInfo->pfnNextGetDeviceProcAddr;
    link->u.pLayerInfo = link->u.pLayerInfo->pNext;

    // The line under test. The layers this stands for call the result without looking at it; this one reports it.
    PFN_vkCreateDevice create = (PFN_vkCreateDevice)next(VK_NULL_HANDLE, "vkCreateDevice");
    Dl_info where = {0};
    const char *library = create != NULL && dladdr((void *)create, &where) != 0 && where.dli_fname != NULL ? where.dli_fname : "nowhere";
    const char *slash = strrchr(library, '/');
    fprintf(stderr, "above: the next link's vkCreateDevice without an instance is in %s\n", slash != NULL ? slash + 1 : library);
    if (create == NULL) return VK_ERROR_INITIALIZATION_FAILED;
    VkResult result = create(physical, info, allocator, out);
    if (result == VK_SUCCESS) next_get_device_proc_addr = next_device;
    return result;
}

static VKAPI_ATTR PFN_vkVoidFunction VKAPI_CALL above_GetDeviceProcAddr(VkDevice device, const char *name)
{
    if (strcmp(name, "vkGetDeviceProcAddr") == 0) return (PFN_vkVoidFunction)above_GetDeviceProcAddr;
    return next_get_device_proc_addr != NULL ? next_get_device_proc_addr(device, name) : NULL;
}

static VKAPI_ATTR PFN_vkVoidFunction VKAPI_CALL above_GetInstanceProcAddr(VkInstance instance, const char *name)
{
    if (strcmp(name, "vkGetInstanceProcAddr") == 0) return (PFN_vkVoidFunction)above_GetInstanceProcAddr;
    if (strcmp(name, "vkCreateInstance") == 0) return (PFN_vkVoidFunction)above_CreateInstance;
    if (strcmp(name, "vkCreateDevice") == 0) return (PFN_vkVoidFunction)above_CreateDevice;
    if (strcmp(name, "vkGetDeviceProcAddr") == 0) return (PFN_vkVoidFunction)above_GetDeviceProcAddr;
    return next_get_instance_proc_addr != NULL ? next_get_instance_proc_addr(instance, name) : NULL;
}

__attribute__((visibility("default"))) VKAPI_ATTR VkResult VKAPI_CALL vkNegotiateLoaderLayerInterfaceVersion(VkNegotiateLayerInterface *version)
{
    if (version == NULL || version->loaderLayerInterfaceVersion < 2) return VK_ERROR_INITIALIZATION_FAILED;
    version->loaderLayerInterfaceVersion = 2;
    version->pfnGetInstanceProcAddr = above_GetInstanceProcAddr;
    version->pfnGetDeviceProcAddr = above_GetDeviceProcAddr;
    version->pfnGetPhysicalDeviceProcAddr = NULL;
    return VK_SUCCESS;
}
