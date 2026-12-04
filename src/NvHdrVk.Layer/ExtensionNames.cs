using System.Runtime.InteropServices;
using Vortice.Vulkan;

namespace NvHdrVk.Layer;

/// <summary>
/// The extensions the layer turns on for itself when the game did not ask for them, and the lists of names that
/// instance and device creation carry. The names are C strings in memory that is never freed, because a pointer to one
/// is handed down the chain.
/// </summary>
internal static unsafe class ExtensionNames
{
    /// <summary>The HDR colour spaces: without it a swapchain can only be sRGB.</summary>
    public static readonly byte* SwapchainColorSpace = Keep("VK_EXT_swapchain_colorspace"u8);

    /// <summary>What <see cref="SwapchainColorSpace"/> depends on, and the sign that an instance will show anything at all.</summary>
    public static readonly byte* Surface = Keep("VK_KHR_surface"u8);

    public static readonly byte* Swapchain = Keep("VK_KHR_swapchain"u8);

    /// <summary>Tells the compositor what peak the picture was made for.</summary>
    public static readonly byte* HdrMetadata = Keep("VK_EXT_hdr_metadata"u8);

    /// <summary>Lets the layer say which two formats its mutable images are viewed in, which some drivers need to keep them fast.</summary>
    public static readonly byte* ImageFormatList = Keep("VK_KHR_image_format_list"u8);

    /// <summary>More names than this in one list is not a list a real program passes: the layer then adds nothing.</summary>
    public const uint MaxNames = 1024;

    public static bool Contains(byte** names, uint count, byte* wanted)
    {
        if (names == null || count > MaxNames)
        {
            return false;
        }

        var name = MemoryMarshal.CreateReadOnlySpanFromNullTerminated(wanted);
        for (var i = 0u; i < count; i++)
        {
            if (names[i] != null && MemoryMarshal.CreateReadOnlySpanFromNullTerminated(names[i]).SequenceEqual(name))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// A copy of a list with up to two names added (a null one is left out). The caller frees it with
    /// <see cref="NativeMemory.Free"/> once the call it was made for has returned.
    /// </summary>
    public static byte** With(byte** names, uint count, byte* first, byte* second, out uint newCount)
    {
        var list = (byte**)NativeMemory.Alloc(count + 2, (nuint)sizeof(byte*));
        for (var i = 0u; i < count; i++)
        {
            list[i] = names[i];
        }

        newCount = count;
        if (first != null)
        {
            list[newCount++] = first;
        }

        if (second != null)
        {
            list[newCount++] = second;
        }

        return list;
    }

    /// <summary>
    /// Whether a physical device has each of two extensions, asked of the chain below. False for both when it cannot be
    /// asked: nothing is then added, which is always safe.
    /// </summary>
    public static void Available(InstanceState instance, VkPhysicalDevice physicalDevice, byte* first, byte* second, out bool hasFirst, out bool hasSecond)
    {
        hasFirst = hasSecond = false;
        var enumerate = instance.Dispatch.EnumerateDeviceExtensionProperties;
        if (enumerate == null)
        {
            return;
        }

        uint count = 0;
        if (enumerate(physicalDevice, null, &count, null) != VkResult.Success || count == 0 || count > 4096)
        {
            return;
        }

        // Zeroed: a chain that writes fewer entries than it counted leaves empty names, not whatever was there.
        var properties = (VkExtensionProperties*)NativeMemory.AllocZeroed(count, (nuint)sizeof(VkExtensionProperties));
        try
        {
            var result = enumerate(physicalDevice, null, &count, properties);
            if (result is not (VkResult.Success or VkResult.Incomplete))
            {
                return;
            }

            var firstName = MemoryMarshal.CreateReadOnlySpanFromNullTerminated(first);
            var secondName = MemoryMarshal.CreateReadOnlySpanFromNullTerminated(second);
            for (var i = 0u; i < count; i++)
            {
                // char extensionName[256] is the structure's first member.
                var name = new ReadOnlySpan<byte>(&properties[i], 256);
                var end = name.IndexOf((byte)0);
                name = end < 0 ? name : name[..end];
                hasFirst |= name.SequenceEqual(firstName);
                hasSecond |= name.SequenceEqual(secondName);
            }
        }
        finally
        {
            NativeMemory.Free(properties);
        }
    }

    private static byte* Keep(ReadOnlySpan<byte> name)
    {
        var copy = (byte*)NativeMemory.AllocZeroed((nuint)name.Length + 1);
        name.CopyTo(new Span<byte>(copy, name.Length));
        return copy;
    }
}
