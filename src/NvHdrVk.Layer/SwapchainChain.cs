using NvVkCommon.Vulkan.Interop;
using Vortice.Vulkan;

namespace NvHdrVk.Layer;

/// <summary>
/// The <c>pNext</c> chain of a game's <c>VkSwapchainCreateInfoKHR</c>, which goes down with the HDR10 swapchain the
/// layer makes in the game's place. The structures the layer knows are passed on as they are, with one exception: the
/// game's list of view formats, which names 8-bit formats and belongs to the images the game gets, not to the HDR10
/// swapchain (the validation layer says so twice: a list without the mutable-format flag, and the layer's own view of
/// the 10-bit format missing from it). A chain with a structure the layer does not know is not converted at all: what
/// it asks for cannot be judged.
/// <para>
/// The chain is the game's memory and is not written to. Taking one structure out of a singly linked list means
/// copying the ones before it, for which their sizes have to be known; that is the other reason for the table here.
/// </para>
/// </summary>
internal static unsafe class SwapchainChain
{
    /// <summary>No chain a program passes is near this long: a longer one is treated as unknown.</summary>
    public const int MaxStructures = 16;

    /// <summary>The largest structure in the table.</summary>
    public const int MaxStructureBytes = 32;

    /// <summary>What <see cref="WithoutFormatList"/> needs to write its copies to.</summary>
    public const int StorageBytes = MaxStructures * MaxStructureBytes;

    public const VkStructureType FormatList = (VkStructureType)1000147000;

    /// <summary>Stands for "too long" where a structure type is reported.</summary>
    public const VkStructureType TooLong = (VkStructureType)0x7FFFFFFF;

    /// <summary>
    /// The size in bytes, on a 64-bit machine, of a structure that may extend a swapchain's create info and that the
    /// HDR10 swapchain can be given as it is (or, for the format list, must not be given); zero for any other.
    /// <para>
    /// Not here on purpose: <c>VkImageUsageFlags2CreateInfoKHR</c>, which replaces the image usage the layer sets.
    /// </para>
    /// </summary>
    public static int SizeOf(VkStructureType type) => (int)type switch
    {
        1000060012 => 24, // VkDeviceGroupSwapchainCreateInfoKHR { modes }
        1000091003 => 24, // VkSwapchainCounterCreateInfoEXT { surfaceCounters }
        1000147000 => 32, // VkImageFormatListCreateInfo { viewFormatCount, pViewFormats }
        1000213001 => 24, // VkSwapchainDisplayNativeHdrCreateInfoAMD { localDimmingEnable }
        1000255000 => 24, // VkSurfaceFullScreenExclusiveInfoEXT { fullScreenExclusive }
        1000255001 => 24, // VkSurfaceFullScreenExclusiveWin32InfoEXT { hmonitor }
        1000275002 => 32, // VkSwapchainPresentModesCreateInfoKHR { presentModeCount, pPresentModes }
        1000275004 => 32, // VkSwapchainPresentScalingCreateInfoKHR { scalingBehavior, presentGravityX, presentGravityY }
        1000292002 => 24, // VkSwapchainPresentBarrierCreateInfoNV { presentBarrierEnable }
        1000338001 => 32, // VkImageCompressionControlEXT { flags, compressionControlPlaneCount, pFixedRateFlags }
        1000505007 => 24, // VkSwapchainLatencyCreateInfoNV { latencyModeEnable }
        _ => 0,
    };

    /// <summary>The type of the first structure in a chain that is not in the table, <see cref="TooLong"/> for a chain too long to look through, or zero.</summary>
    public static VkStructureType FirstUnknown(void* chain)
    {
        var links = 0;
        for (var item = (ChainHeader*)chain; item != null; item = item->PNext)
        {
            if (++links > MaxStructures)
            {
                return TooLong;
            }

            if (SizeOf(item->SType) == 0)
            {
                return item->SType == 0 ? TooLong : item->SType;
            }
        }

        return 0;
    }

    public static bool HasFormatList(void* chain)
    {
        var links = 0;
        for (var item = (ChainHeader*)chain; item != null && links < MaxStructures; item = item->PNext, links++)
        {
            if (item->SType == FormatList)
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// A chain with everything the game's has except its lists of view formats. The structures before the last list are
    /// copied into <paramref name="storage"/> (<see cref="StorageBytes"/> bytes, which must stay alive as long as the
    /// result is used); what follows it is the game's own. A chain without a list is returned as it is. Only for a
    /// chain <see cref="FirstUnknown"/> found nothing in.
    /// </summary>
    public static void* WithoutFormatList(void* chain, byte* storage)
    {
        // Everything after the last list is shared; everything before it is copied, lists left out.
        ChainHeader* lastList = null;
        var links = 0;
        for (var item = (ChainHeader*)chain; item != null && links < MaxStructures; item = item->PNext, links++)
        {
            if (item->SType == FormatList)
            {
                lastList = item;
            }
        }

        if (lastList == null)
        {
            return chain;
        }

        ChainHeader* head = lastList->PNext;
        ChainHeader** tail = &head;
        var used = 0;
        for (var item = (ChainHeader*)chain; item != lastList; item = item->PNext)
        {
            if (item->SType == FormatList)
            {
                continue;
            }

            var size = SizeOf(item->SType);
            var copy = (ChainHeader*)(storage + used);
            Buffer.MemoryCopy(item, copy, StorageBytes - used, size);
            used += MaxStructureBytes;
            copy->PNext = lastList->PNext;
            *tail = copy;
            tail = &copy->PNext;
        }

        return head;
    }
}
