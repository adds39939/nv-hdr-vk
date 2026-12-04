using System.Reflection;
using System.Runtime;
using NvHdrVk.Vulkan.Tests.Support;

namespace NvHdrVk.Vulkan.Tests;

/// <summary>
/// The allocation tests demand exactly zero bytes, which holds only if the thread allocation counter is exact. Under
/// concurrent (background) GC a gen2 collection triggered by another thread can move it by a few KB on a thread that
/// allocated nothing, so this test project turns concurrent GC off and measures in serial collections. Nothing here
/// needs a GPU.
/// </summary>
public class GcConfigurationTests
{
    /// <summary>The csproj's TieredPGO=false reaches the test host (see the comment there).</summary>
    [Fact]
    public void Test_host_runs_without_dynamic_pgo() =>
        Assert.True(AppContext.TryGetSwitch("System.Runtime.TieredPGO", out var pgo) && !pgo, "System.Runtime.TieredPGO is not false in this host");

    [Fact]
    public void Test_host_uses_workstation_gc_without_background_collections()
    {
        Assert.False(GCSettings.IsServerGC);

        // Batch is what the runtime reports when concurrent GC is off; Interactive means it is on.
        Assert.Equal(GCLatencyMode.Batch, GCSettings.LatencyMode);
    }

    [Theory]
    [InlineData(typeof(GpuSerialDefinition), typeof(AllocationTests), GpuSerialDefinition.Name)]
    [InlineData(typeof(FakeDeviceDefinition), typeof(FakeDeviceTests), FakeDeviceDefinition.Name)]
    public void Allocation_measurements_run_in_serial_collections(Type definition, Type tests, string name)
    {
        var attribute = definition.GetCustomAttribute<CollectionDefinitionAttribute>();
        Assert.NotNull(attribute);
        Assert.True(attribute.DisableParallelization);
        Assert.Equal(name, tests.GetCustomAttribute<CollectionAttribute>()?.Name);
    }

    /// <summary>
    /// The loader in this process must not load this project's own implicit layer from the user's home, and it reads
    /// the real environment, not .NET's copy of it.
    /// </summary>
    [Fact]
    public void The_projects_own_layer_is_kept_out_of_this_process()
    {
        Assert.Equal("1", Environment.GetEnvironmentVariable("DISABLE_NV_HDR_VK"));
        if (!OperatingSystem.IsWindows())
        {
            Assert.Equal("1", ProcessEnvironment.Native("DISABLE_NV_HDR_VK"));
        }
    }
}
