namespace NvHdrVk.Layer.Tests;

/// <summary>
/// The published library (the NativeAOT one that games load), driven by the C harness in <c>tools/layer-harness</c>:
/// a stand-in for the loader that needs no GPU. This is where the answers about the runtime in someone else's process
/// are checked: what it does to signal handlers, unloading, threads and fork, and what a present costs from outside.
/// </summary>
[Trait("Category", "Artifacts")]
public class HarnessTests
{
    private static Dictionary<string, string> RunHarness(params string[] sections)
    {
        Artifacts.NeedLayer();
        Artifacts.NeedHarness();
        var result = Artifacts.Run(Artifacts.Harness, [Artifacts.Layer, .. sections], timeoutSeconds: 300);
        Assert.True(result.ExitCode == 0, $"the harness exited {result.ExitCode}:\n{result.Output}\n{result.Error}");
        Assert.DoesNotContain("FAIL", result.Output, StringComparison.Ordinal);
        var values = ProgramResult.Values(result.Output);
        Assert.Equal("0", values["failures"]);
        return values;
    }

    [Fact]
    public void The_library_answers_the_loader_as_a_layer_should()
    {
        var values = RunHarness("functions");
        Assert.Equal("1", values["functions_checked"]);
        Assert.Equal("VK_LAYER_NVHDRVK_sdr_to_hdr", values["layer_name"]);
    }

    /// <summary>
    /// The runtime takes SIGSEGV and SIGFPE (passing on what is not its own), one real-time signal for stopping
    /// threads during a collection, and ignores SIGPIPE. Anything more would be news, and must be looked at.
    /// </summary>
    [Fact]
    public void The_runtime_changes_four_signal_dispositions_and_passes_faults_on()
    {
        Artifacts.NeedLayer();
        Artifacts.NeedHarness();
        var result = Artifacts.Run(Artifacts.Harness, [Artifacts.Layer, "signals"], timeoutSeconds: 300);
        Assert.True(result.ExitCode == 0, result.Output + result.Error);
        var values = ProgramResult.Values(result.Output);

        // Nothing happens when the library is opened: the runtime starts with the first call into it.
        Assert.Equal("0", values["signals_changed_after_dlopen"]);
        Assert.Equal("0", values["after_dlopen_threads"]);

        var changed = result.Output.Split('\n').Where(l => l.StartsWith("signal_after_start=", StringComparison.Ordinal)).ToArray();
        Assert.Equal(4, changed.Length);
        Assert.Contains(changed, l => l.Contains("name=SIGSEGV handler_in=libVkLayer_nvhdrvk.so", StringComparison.Ordinal) && l.Contains("SA_ONSTACK", StringComparison.Ordinal));
        Assert.Contains(changed, l => l.Contains("name=SIGFPE handler_in=libVkLayer_nvhdrvk.so", StringComparison.Ordinal) && l.Contains("SA_ONSTACK", StringComparison.Ordinal));
        Assert.Contains(changed, l => l.Contains("name=SIGPIPE handler_in=SIG_IGN", StringComparison.Ordinal));
        Assert.Contains(changed, l => l.Contains("name=SIGRTMIN+0 handler_in=libVkLayer_nvhdrvk.so", StringComparison.Ordinal));

        // A fault in code that is not the layer's reaches the handler that was there first, on that handler's stack.
        Assert.Equal("1", values["segv_reaches_previous_handler"]);
        Assert.Equal("1", values["segv_previous_handler_on_alternate_stack"]);
        Assert.Equal("1", values["fpe_reaches_previous_handler"]);
        Assert.Equal("1", values["alternate_stack_kept"]);

        // And when the host replaces the runtime's handlers afterwards, as Wine does, the layer goes on working.
        Assert.Equal("1", values["works_after_handlers_replaced"]);
        Assert.Equal("1", values["segv_reaches_replacing_handler"]);

        // One thread: the runtime's finalizer thread. The layer starts none of its own.
        Assert.Equal("1", values["running_threads"]);
    }

    /// <summary>The loader closes the library with the last instance. It must stay mapped: the runtime cannot be unloaded.</summary>
    [Fact]
    public void The_library_survives_being_closed()
    {
        var values = RunHarness("unload");
        Assert.Equal("1", values["mapped_after_dlclose"]);
        Assert.Equal("1", values["same_address_after_reopen"]);
        Assert.Equal("1", values["works_after_reopen"]);
    }

    [Fact]
    public void Instances_created_and_destroyed_in_a_loop_leave_no_threads_and_no_mappings()
    {
        var values = RunHarness("cycles");
        Assert.Equal("1000", values["cycles"]);
        Assert.Equal("0", values["cycles_thread_growth"]);
        Assert.Equal("0", values["cycles_virtual_growth_kb"]);

        // Each cycle leaves about 9 KB for the collector, which has not run by 1,000 cycles; a run of 200,000 is flat
        // after its first collection. This only catches a gross leak.
        Assert.InRange(ProgramResult.Number(values, "cycles_resident_growth_kb"), 0, 32 * 1024);
    }

    [Fact]
    public void Threads_and_forked_children_can_use_the_layer()
    {
        var values = RunHarness("threads", "fork");
        Assert.Equal("8_of_8", values["threads_ok"]);
        Assert.Equal("1", values["bystander_ran"]);
        Assert.Equal("0", values["threads_after_join"]);
        Assert.Equal("exit_0", values["fork_child_exit"]);
        Assert.Equal("exit_0", values["fork_child_present"]);
        Assert.Equal("exit_0", values["fork_child_create"]);
        Assert.Equal("1", values["parent_works_after_fork"]);
    }

    /// <summary>
    /// A forked child's log lines carry the child's process id, not the parent's (the runtime remembers the id it
    /// was started with), and the parent's still carry its own.
    /// </summary>
    [Fact]
    public void A_forked_child_logs_under_its_own_process_id()
    {
        Artifacts.NeedLayer();
        Artifacts.NeedHarness();
        var state = Path.Combine(NvHdrVk.Tests.Shared.IsolatedSettings.Directory, "fork-state");
        var result = Artifacts.Run(Artifacts.Harness, [Artifacts.Layer, "fork"], new Dictionary<string, string?> { ["XDG_STATE_HOME"] = state }, timeoutSeconds: 300);
        Assert.True(result.ExitCode == 0, result.Output + result.Error);
        var values = ProgramResult.Values(result.Output);
        Assert.Equal("exit_0", values["fork_child_create"]);

        var lines = File.ReadAllLines(Path.Combine(state, "nv-hdr-vk", LayerLog.FileName));
        var child = $"nvhdr[{values["fork_child_create_pid"]}] ";
        var parent = $"nvhdr[{values["fork_parent_pid"]}] ";
        Assert.Contains(lines, l => l.StartsWith(child, StringComparison.Ordinal) && l.Contains("instance 3 created", StringComparison.Ordinal));
        Assert.Contains(lines, l => l.StartsWith(child, StringComparison.Ordinal) && l.Contains("device 3 destroyed", StringComparison.Ordinal));
        Assert.Contains(lines, l => l.StartsWith(parent, StringComparison.Ordinal) && l.Contains("instance 1 created", StringComparison.Ordinal));
        Assert.Contains(lines, l => l.StartsWith(parent, StringComparison.Ordinal) && l.Contains("instance 2 destroyed", StringComparison.Ordinal));
        Assert.All(lines, l => Assert.True(l.StartsWith(child, StringComparison.Ordinal) || l.StartsWith(parent, StringComparison.Ordinal), l));
    }

    /// <summary>The same with a collection forced every 50 presents: threads are stopped and restarted while they present.</summary>
    [Fact]
    public void Collections_while_threads_present_and_in_a_forked_child_are_safe()
    {
        Artifacts.NeedLayer();
        Artifacts.NeedHarness();
        var environment = new Dictionary<string, string?> { ["NV_HDR_VK_TEST_GC_EVERY"] = "50" };
        var result = Artifacts.Run(Artifacts.Harness, [Artifacts.Layer, "threads", "fork", "unload"], environment, timeoutSeconds: 600);
        Assert.True(result.ExitCode == 0, result.Output + result.Error);
        var values = ProgramResult.Values(result.Output);
        Assert.Equal("0", values["failures"]);
        Assert.Equal("8_of_8", values["threads_ok"]);
        Assert.Equal("exit_0", values["fork_child_present"]);
        Assert.Equal("exit_0", values["fork_child_create"]);
        Assert.Equal("1", values["works_after_reopen"]);
    }

    /// <summary>The phase's limit is 5 µs at the 99th percentile. Measured from outside the layer, clock readings included.</summary>
    [Fact]
    public void A_present_through_the_layer_costs_far_less_than_five_microseconds()
    {
        var values = RunHarness("overhead");
        Assert.InRange(ProgramResult.Number(values, "through_layer_p99_ns"), 1, 5_000);
        Assert.InRange(double.Parse(values["through_layer_mean_ns"], System.Globalization.CultureInfo.InvariantCulture), 1, 2_000);
    }

    /// <summary>Only the loader's entry points are exported, and the library is marked as never to be unloaded.</summary>
    [Fact]
    public void The_library_exports_three_functions_and_cannot_be_unloaded()
    {
        Artifacts.NeedLayer();
        ProgramResult symbols, dynamic;
        try
        {
            symbols = Artifacts.Run("nm", ["-D", "--defined-only", Artifacts.Layer]);
            dynamic = Artifacts.Run("readelf", ["-d", Artifacts.Layer]);
        }
        catch (System.ComponentModel.Win32Exception)
        {
            Assert.Skip("nm and readelf (binutils) are not installed");
            return;
        }

        var exported = symbols.Output.Split('\n', StringSplitOptions.RemoveEmptyEntries)
            .Select(l => l.Split(' ', StringSplitOptions.RemoveEmptyEntries))
            .Where(parts => parts.Length == 3 && parts[1] is "T" or "W" or "D" or "B")
            .Select(parts => parts[2].Split('@')[0])
            .Order(StringComparer.Ordinal);
        Assert.Equal(["vkGetDeviceProcAddr", "vkGetInstanceProcAddr", "vkNegotiateLoaderLayerInterfaceVersion"], exported);

        Assert.Contains("NODELETE", dynamic.Output, StringComparison.Ordinal);
        var needed = dynamic.Output.Split('\n').Where(l => l.Contains("(NEEDED)", StringComparison.Ordinal)).Select(l => l[(l.IndexOf('[', StringComparison.Ordinal) + 1)..].TrimEnd(']', ' ')).Order(StringComparer.Ordinal);
        Assert.Equal(["ld-linux-x86-64.so.2", "libc.so.6", "libm.so.6"], needed);
    }
}
