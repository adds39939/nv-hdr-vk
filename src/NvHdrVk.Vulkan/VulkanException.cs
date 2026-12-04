using Vortice.Vulkan;

namespace NvHdrVk.Vulkan;

/// <summary>
/// A Vulkan call failed. Everything in this library that creates something reports failure with this one type, having
/// destroyed what it had made so far, so a caller in a game's process has one thing to catch before it falls back.
/// </summary>
public sealed class VulkanException : Exception
{
    public VulkanException()
    {
    }

    public VulkanException(string message)
        : base(message)
    {
    }

    public VulkanException(string message, Exception innerException)
        : base(message, innerException)
    {
    }

    public VulkanException(VkResult result, string call)
        : base($"{call} failed: {result}")
    {
        Result = result;
        Call = call;
    }

    public VulkanException(VkResult result, string call, string message)
        : base(message)
    {
        Result = result;
        Call = call;
    }

    /// <summary>What the call returned. <see cref="VkResult.ErrorUnknown"/> when the failure had no code of its own.</summary>
    public VkResult Result { get; } = VkResult.ErrorUnknown;

    /// <summary>The function that failed, by its Vulkan name (<c>vkCreateImage</c>).</summary>
    public string Call { get; } = string.Empty;

    /// <summary>Throws for error codes (negative); success and status codes pass.</summary>
    internal static void Check(VkResult result, string call)
    {
        if (result < 0)
        {
            Throw(result, call);
        }
    }

    private static void Throw(VkResult result, string call) => throw new VulkanException(result, call);
}
