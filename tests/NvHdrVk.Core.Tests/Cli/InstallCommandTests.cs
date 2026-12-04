using NvHdrVk.Cli;
using NvHdrVk.Core.Install;
using NvHdrVk.Core.Sdk;

namespace NvHdrVk.Core.Tests.Cli;

/// <summary><c>nvhdr install</c> and <c>uninstall</c>, against a made-up home directory: the user's is never touched.</summary>
public class InstallCommandTests
{
    /// <summary>A file standing in for the published layer; with <paramref name="menu"/>, the library that draws the menu beside it, as a publish leaves it.</summary>
    private static string MakeLayer(FakeMachine machine, string content = "layer", string? menu = null)
    {
        var path = Path.Combine(machine.Scratch, "built", LayerInstall.LibraryFileName);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, content);
        var beside = Path.Combine(Path.GetDirectoryName(path)!, LayerInstall.MenuLibraryFileName);
        File.Delete(beside);
        if (menu is not null)
        {
            File.WriteAllText(beside, menu);
        }

        return path;
    }

    [Fact]
    public void Install_puts_the_library_and_a_manifest_that_names_it_under_the_data_home()
    {
        var machine = new FakeMachine();
        var built = MakeLayer(machine);
        var (exit, output, error) = machine.Invoke("install", "--layer", built, "--no-sdk");
        Assert.Equal(0, exit);
        Assert.Equal("", error);
        Assert.Contains($"Installed {machine.InstalledLibrary}\n", output, StringComparison.Ordinal);
        Assert.Contains($"Installed {machine.InstalledManifest}\n", output, StringComparison.Ordinal);
        Assert.Contains("NV_HDR_VK=1 %command%", output, StringComparison.Ordinal);

        Assert.Equal("layer", File.ReadAllText(machine.InstalledLibrary));
        var manifest = LayerInstall.ReadManifest(File.ReadAllText(machine.InstalledManifest));
        Assert.Null(manifest.Error);
        Assert.Equal(machine.InstalledLibrary, manifest.LibraryPath);
        Assert.Equal(LayerInstall.LayerName, manifest.Name);

        // Nothing else was made: no temporary files left beside either.
        Assert.Equal([machine.InstalledLibrary], Directory.GetFiles(Path.GetDirectoryName(machine.InstalledLibrary)!));
        Assert.Equal([machine.InstalledManifest], Directory.GetFiles(Path.GetDirectoryName(machine.InstalledManifest)!));
    }

    /// <summary>A file standing in for the published nvhdr, which is what runs when a user installs.</summary>
    private static string MakeProgram(FakeMachine machine, string content = "program")
    {
        var path = Path.Combine(machine.Scratch, "published", "nvhdr");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, content);
        if (!OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute | UnixFileMode.GroupRead | UnixFileMode.GroupExecute);
        }

        return path;
    }

    /// <summary>The layer starts the program that builds TrueHDR's tables from beside its own library: install puts it there.</summary>
    [Fact]
    public void Install_puts_the_program_itself_beside_the_library_and_uninstall_removes_it()
    {
        var machine = new FakeMachine();
        machine.ProgramFile = MakeProgram(machine);
        var (exit, output, error) = machine.Invoke("install", "--layer", MakeLayer(machine, menu: "menu"), "--no-sdk");
        Assert.Equal(0, exit);
        Assert.Equal("", error);
        Assert.Equal(
            [$"Installed {machine.InstalledLibrary}", $"Installed {machine.InstalledBuilder}", $"Installed {machine.InstalledMenuLibrary}", $"Installed {machine.InstalledManifest}"],
            output.Split('\n').Where(l => l.StartsWith("Installed ", StringComparison.Ordinal)));
        Assert.DoesNotContain("Not installed", output, StringComparison.Ordinal);
        Assert.Contains("'nvhdr uninstall' removes these files.", output, StringComparison.Ordinal);

        Assert.Equal(Path.Combine(Path.GetDirectoryName(machine.InstalledLibrary)!, "nvhdr"), machine.InstalledBuilder);
        Assert.Equal("program", File.ReadAllText(machine.InstalledBuilder));
        Assert.Equal("program", File.ReadAllText(machine.ProgramFile));

        // And the library that draws the menu, which the layer loads from beside itself.
        Assert.Equal(Path.Combine(Path.GetDirectoryName(machine.InstalledLibrary)!, "cimgui.so"), machine.InstalledMenuLibrary);
        Assert.Equal("menu", File.ReadAllText(machine.InstalledMenuLibrary));
        if (!OperatingSystem.IsWindows())
        {
            // It is run from there: the copy can be.
            Assert.Equal(File.GetUnixFileMode(machine.ProgramFile), File.GetUnixFileMode(machine.InstalledBuilder));
            Assert.True(File.GetUnixFileMode(machine.InstalledBuilder).HasFlag(UnixFileMode.UserExecute));
        }

        // No temporary file is left beside them.
        Assert.Equal(
            [.. new[] { machine.InstalledLibrary, machine.InstalledBuilder, machine.InstalledMenuLibrary }.Order(StringComparer.Ordinal)],
            Directory.GetFiles(Path.GetDirectoryName(machine.InstalledLibrary)!).Order(StringComparer.Ordinal));

        (exit, output, error) = machine.Invoke("uninstall");
        Assert.True(exit == 0, error);
        Assert.Equal(
            [$"Removed {machine.InstalledManifest}", $"Removed {machine.InstalledLibrary}", $"Removed {machine.InstalledBuilder}", $"Removed {machine.InstalledMenuLibrary}"],
            output.Split('\n').Where(l => l.StartsWith("Removed ", StringComparison.Ordinal)));
        Assert.False(File.Exists(machine.InstalledBuilder));
        Assert.False(Directory.Exists(Path.GetDirectoryName(machine.InstalledLibrary)));
        Assert.Equal("program", File.ReadAllText(machine.ProgramFile));
    }

    [Fact]
    public void Installing_again_replaces_the_program_too_and_never_writes_through_a_link()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "symbolic links need a privilege on Windows, and the layer is not installed there");
        var machine = new FakeMachine();
        machine.ProgramFile = MakeProgram(machine, "one");
        Assert.Equal(0, machine.Invoke("install", "--layer", MakeLayer(machine), "--no-sdk").Exit);
        Assert.Equal("one", File.ReadAllText(machine.InstalledBuilder));

        // A newer program, and at the temporary name a link to a file that is someone else's.
        machine.ProgramFile = MakeProgram(machine, "two");
        var precious = Path.Combine(machine.Scratch, "precious");
        File.WriteAllText(precious, "untouched");
        File.CreateSymbolicLink(machine.InstalledBuilder + InstallCommand.TemporarySuffix, precious);
        Assert.Equal(0, machine.Invoke("install", "--layer", MakeLayer(machine), "--no-sdk").Exit);
        Assert.Equal("two", File.ReadAllText(machine.InstalledBuilder));
        Assert.Null(new FileInfo(machine.InstalledBuilder).LinkTarget);
        Assert.Equal("untouched", File.ReadAllText(precious));
        Assert.Equal(2, Directory.GetFiles(Path.GetDirectoryName(machine.InstalledLibrary)!).Length);

        // The installed program installing again (it is its own source): still there, still whole.
        machine.ProgramFile = machine.InstalledBuilder;
        Assert.Equal(0, machine.Invoke("install", "--layer", MakeLayer(machine), "--no-sdk").Exit);
        Assert.Equal("two", File.ReadAllText(machine.InstalledBuilder));

        // What an interrupted install left is cleared away by uninstall with the rest.
        File.WriteAllText(machine.InstalledBuilder + InstallCommand.TemporarySuffix, "left over");
        Assert.Equal(0, machine.Invoke("uninstall").Exit);
        Assert.False(Directory.Exists(Path.GetDirectoryName(machine.InstalledLibrary)));
    }

    /// <summary>
    /// Only a program that runs on its own is any use beside the layer. A development build is a small launcher that
    /// needs its .dll and the .NET runtime; a test host is not the program at all. The layer is installed all the
    /// same, and the user is told what is missing and what that means.
    /// </summary>
    [Fact]
    public void A_program_that_cannot_run_on_its_own_is_not_installed_and_the_layer_still_is()
    {
        var machine = new FakeMachine();
        var (exit, output, error) = machine.Invoke("install", "--layer", MakeLayer(machine), "--no-sdk");
        Assert.Equal(0, exit);
        Assert.Equal("", error);
        Assert.Contains(
            $"Not installed: {machine.InstalledBuilder}, the program that builds TrueHDR's tables for the layer, because this is not the nvhdr program itself running. Until 'nvhdr install' is run from the published nvhdr, games are shown as SDR and not converted.\n",
            output,
            StringComparison.Ordinal);
        Assert.True(File.Exists(machine.InstalledLibrary));
        Assert.False(File.Exists(machine.InstalledBuilder));

        machine.ProgramFile = MakeProgram(machine);
        File.WriteAllText(Path.ChangeExtension(machine.ProgramFile, ".dll"), "");
        (exit, output, _) = machine.Invoke("install", "--layer", MakeLayer(machine), "--no-sdk");
        Assert.Equal(0, exit);
        Assert.Contains($"because {machine.ProgramFile} is a development build that needs the files beside it (publish it: dotnet publish src/NvHdrVk.Cli -c Release -r linux-x64).", output, StringComparison.Ordinal);
        Assert.False(File.Exists(machine.InstalledBuilder));

        machine.ProgramFile = Path.Combine(machine.Scratch, "gone", "nvhdr");
        (exit, output, _) = machine.Invoke("install", "--layer", MakeLayer(machine), "--no-sdk");
        Assert.Equal(0, exit);
        Assert.Contains($"because {machine.ProgramFile} is not there.", output, StringComparison.Ordinal);

        // A builder from an earlier install is left: it is not this install's to judge. The layer goes on using
        // it, and that is what is said.
        File.WriteAllText(machine.InstalledBuilder, "earlier");
        (exit, output, _) = machine.Invoke("install", "--layer", MakeLayer(machine), "--no-sdk");
        Assert.Equal(0, exit);
        Assert.Contains(
            $"Not replaced: {machine.InstalledBuilder}, the program that builds TrueHDR's tables for the layer, because {machine.ProgramFile} is not there. The one an earlier install left is still there and the layer uses it; run 'nvhdr install' from the published nvhdr to bring it up to date.",
            output,
            StringComparison.Ordinal);
        Assert.DoesNotContain("Until 'nvhdr install' is run from the published nvhdr", output, StringComparison.Ordinal);
        Assert.Equal("earlier", File.ReadAllText(machine.InstalledBuilder));
    }

    /// <summary>
    /// The library that draws the menu is published beside the layer. A layer given without it (built and not
    /// published, or copied alone) is installed all the same, and the user is told that the menu will not open; one
    /// an earlier install left stays, and a newer one replaces it.
    /// </summary>
    [Fact]
    public void A_layer_without_the_menus_library_is_installed_and_says_that_the_menu_will_not_open()
    {
        var machine = new FakeMachine();
        var built = MakeLayer(machine);
        var beside = Path.Combine(Path.GetDirectoryName(built)!, "cimgui.so");
        var (exit, output, error) = machine.Invoke("install", "--layer", built, "--no-sdk");
        Assert.Equal(0, exit);
        Assert.Equal("", error);
        Assert.Contains(
            $"Not installed: {machine.InstalledMenuLibrary}, the library that draws the menu, because {beside} is not there: it is published with the layer. Until it is installed the menu does not open; games are converted all the same.\n",
            output,
            StringComparison.Ordinal);
        Assert.True(File.Exists(machine.InstalledLibrary));
        Assert.False(File.Exists(machine.InstalledMenuLibrary));

        Assert.Equal(0, machine.Invoke("install", "--layer", MakeLayer(machine, menu: "one"), "--no-sdk").Exit);
        Assert.Equal("one", File.ReadAllText(machine.InstalledMenuLibrary));

        (exit, output, _) = machine.Invoke("install", "--layer", MakeLayer(machine), "--no-sdk");
        Assert.Equal(0, exit);
        Assert.Contains(
            $"Not replaced: {machine.InstalledMenuLibrary}, the library that draws the menu, because {beside} is not there. The one an earlier install left is still there and the layer uses it.\n",
            output,
            StringComparison.Ordinal);
        Assert.Equal("one", File.ReadAllText(machine.InstalledMenuLibrary));

        Assert.Equal(0, machine.Invoke("install", "--layer", MakeLayer(machine, menu: "two"), "--no-sdk").Exit);
        Assert.Equal("two", File.ReadAllText(machine.InstalledMenuLibrary));
        Assert.Equal(0, machine.Invoke("uninstall").Exit);
        Assert.False(Directory.Exists(Path.GetDirectoryName(machine.InstalledLibrary)));
    }

    /// <summary>The tables are the layer's and nothing else's: they go with it, and what is not the cache's stays.</summary>
    [Fact]
    public void Uninstall_empties_the_cache_of_tables()
    {
        var machine = new FakeMachine();
        Assert.Equal(0, machine.Invoke("install", "--layer", MakeLayer(machine), "--no-sdk").Exit);
        Directory.CreateDirectory(machine.TableDirectory);
        foreach (var name in new[] { "truehdr-p1000-m50-c100-s100.tbl", "truehdr-p650-m50-c100-s100.tbl", "truehdr-p650-m50-c100-s100.tbl.failed", "truehdr-p1000-m50-c100-s100.tbl.lock", "truehdr-p400-m50-c100-s100.tbl.77-1.tmp" })
        {
            File.WriteAllText(Path.Combine(machine.TableDirectory, name), "");
        }

        var theirs = Path.Combine(machine.TableDirectory, "notes.txt");
        File.WriteAllText(theirs, "mine");
        var (exit, output, error) = machine.Invoke("uninstall");
        Assert.True(exit == 0, error);
        Assert.Contains($"Removed 2 TrueHDR tables from {machine.TableDirectory}\n", output, StringComparison.Ordinal);
        Assert.Equal([theirs], Directory.GetFileSystemEntries(machine.TableDirectory));

        // With nothing else in it the directory goes too, and the cache directory above it.
        File.Delete(theirs);
        File.WriteAllText(Path.Combine(machine.TableDirectory, "truehdr-p1000-m50-c100-s100.tbl"), "");
        (exit, output, _) = machine.Invoke("uninstall");
        Assert.Equal(0, exit);
        Assert.Contains($"Removed 1 TrueHDR table from {machine.TableDirectory}\n", output, StringComparison.Ordinal);
        Assert.False(Directory.Exists(Path.GetDirectoryName(machine.TableDirectory)));
        Assert.True(Directory.Exists(machine.CacheHome));

        // Nothing there: nothing said.
        (exit, output, _) = machine.Invoke("uninstall");
        Assert.Equal(0, exit);
        Assert.DoesNotContain("TrueHDR table", output, StringComparison.Ordinal);

        // The links that give NVIDIA's feature libcuda.so by that name go too, with no table directory beside them.
        if (!OperatingSystem.IsWindows())
        {
            var cache = Path.GetDirectoryName(machine.TableDirectory)!;
            var names = CudaName.DirectoryFor(cache, "/run/host/usr/lib/libcuda.so.620.70.06");
            Directory.CreateDirectory(names);
            File.CreateSymbolicLink(Path.Combine(names, CudaName.Unversioned), "/run/host/usr/lib/libcuda.so.620.70.06");
            Assert.Equal(0, machine.Invoke("uninstall").Exit);
            Assert.False(Directory.Exists(cache));
        }
    }

    [Fact]
    public void Installing_again_replaces_both_and_leaves_other_layers_manifests_alone()
    {
        var machine = new FakeMachine();
        var other = Path.Combine(Path.GetDirectoryName(machine.InstalledManifest)!, "steamoverlay_x86_64.json");
        Directory.CreateDirectory(Path.GetDirectoryName(other)!);
        File.WriteAllText(other, "{}");
        Assert.Equal(0, machine.Invoke("install", "--layer", MakeLayer(machine, "one"), "--no-sdk").Exit);
        Assert.Equal(0, machine.Invoke("install", "--layer", MakeLayer(machine, "two"), "--no-sdk").Exit);
        Assert.Equal("two", File.ReadAllText(machine.InstalledLibrary));
        Assert.Equal("{}", File.ReadAllText(other));

        var (exit, output, _) = machine.Invoke("uninstall");
        Assert.Equal(0, exit);
        Assert.Contains($"Removed {machine.InstalledManifest}\n", output, StringComparison.Ordinal);
        Assert.Contains($"Removed {machine.InstalledLibrary}\n", output, StringComparison.Ordinal);
        Assert.False(File.Exists(machine.InstalledManifest));
        Assert.False(File.Exists(machine.InstalledLibrary));
        Assert.False(Directory.Exists(Path.GetDirectoryName(machine.InstalledLibrary)));
        Assert.Equal("{}", File.ReadAllText(other));

        (exit, output, _) = machine.Invoke("uninstall");
        Assert.Equal(0, exit);
        Assert.Contains("The layer is not installed: nothing to remove.", output, StringComparison.Ordinal);
    }

    /// <summary>The SDK's files will live in the same directory; uninstalling the layer must not take them with it.</summary>
    [Fact]
    public void Uninstall_keeps_a_data_directory_that_has_other_things_in_it()
    {
        var machine = new FakeMachine();
        Assert.Equal(0, machine.Invoke("install", "--layer", MakeLayer(machine), "--no-sdk").Exit);
        var sdkFile = Path.Combine(Path.GetDirectoryName(machine.InstalledLibrary)!, "sdk", "x");
        Directory.CreateDirectory(Path.GetDirectoryName(sdkFile)!);
        File.WriteAllText(sdkFile, "");
        Assert.Equal(0, machine.Invoke("uninstall").Exit);
        Assert.True(File.Exists(sdkFile));
    }

    [Fact]
    public void Uninstall_leaves_a_manifest_that_describes_another_layer()
    {
        var machine = new FakeMachine();
        Assert.Equal(0, machine.Invoke("install", "--layer", MakeLayer(machine), "--no-sdk").Exit);
        const string Theirs = """{ "file_format_version": "1.0.0", "layer": { "name": "VK_LAYER_someone_else", "library_path": "/x.so" } }""";
        File.WriteAllText(machine.InstalledManifest, Theirs);

        var (exit, output, error) = machine.Invoke("uninstall");
        Assert.Equal(1, exit);
        Assert.Equal("", output);
        Assert.Equal($"nvhdr: {machine.InstalledManifest} was left as it is: it describes VK_LAYER_someone_else, not {LayerInstall.LayerName}.\n", error);
        Assert.Equal(Theirs, File.ReadAllText(machine.InstalledManifest));
        Assert.True(File.Exists(machine.InstalledLibrary));

        // A file of that name that is no manifest at all is this layer's own, damaged: it goes.
        File.WriteAllText(machine.InstalledManifest, "not json");
        Assert.Equal(0, machine.Invoke("uninstall").Exit);
        Assert.False(File.Exists(machine.InstalledManifest));
        Assert.False(File.Exists(machine.InstalledLibrary));
    }

    [Fact]
    public void What_an_interrupted_install_or_a_stray_link_left_is_cleared_away()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "symbolic links need a privilege on Windows, and the layer is not installed there");
        var machine = new FakeMachine();
        var built = MakeLayer(machine, "new layer");
        Directory.CreateDirectory(Path.GetDirectoryName(machine.InstalledLibrary)!);
        Directory.CreateDirectory(Path.GetDirectoryName(machine.InstalledManifest)!);

        // A link at the temporary name, pointing at a file that is someone else's: the copy must not go through it.
        var precious = Path.Combine(machine.Scratch, "precious");
        File.WriteAllText(precious, "untouched");
        File.CreateSymbolicLink(machine.InstalledLibrary + InstallCommand.TemporarySuffix, precious);
        File.WriteAllText(machine.InstalledManifest + InstallCommand.TemporarySuffix, "half a manifest");

        Assert.Equal(0, machine.Invoke("install", "--layer", built, "--no-sdk").Exit);
        Assert.Equal("untouched", File.ReadAllText(precious));
        Assert.Equal("new layer", File.ReadAllText(machine.InstalledLibrary));
        Assert.Null(new FileInfo(machine.InstalledLibrary).LinkTarget);
        Assert.Null(LayerInstall.ReadManifest(File.ReadAllText(machine.InstalledManifest)).Error);
        Assert.Equal([machine.InstalledLibrary], Directory.GetFiles(Path.GetDirectoryName(machine.InstalledLibrary)!));
        Assert.Equal([machine.InstalledManifest], Directory.GetFiles(Path.GetDirectoryName(machine.InstalledManifest)!));

        // Uninstall: a manifest that is a link to nowhere is removed like any other, and so are leftovers.
        File.Delete(machine.InstalledManifest);
        File.CreateSymbolicLink(machine.InstalledManifest, Path.Combine(machine.Scratch, "gone"));
        File.WriteAllText(machine.InstalledLibrary + InstallCommand.TemporarySuffix, "left over");
        var (exit, output, error) = machine.Invoke("uninstall");
        Assert.True(exit == 0, error);
        Assert.Contains($"Removed {machine.InstalledManifest}\n", output, StringComparison.Ordinal);
        Assert.Empty(Directory.GetFileSystemEntries(Path.GetDirectoryName(machine.InstalledManifest)!));
        Assert.False(Directory.Exists(Path.GetDirectoryName(machine.InstalledLibrary)));
    }

    [Fact]
    public void A_relative_data_home_is_installed_past_with_a_warning()
    {
        var machine = new FakeMachine();
        machine.Environment["XDG_DATA_HOME"] = "share";
        var (exit, output, error) = machine.Invoke("install", "--layer", MakeLayer(machine), "--no-sdk");
        Assert.Equal(0, exit);
        var library = Path.Combine(machine.Environment["HOME"], ".local", "share", "nv-hdr-vk", LayerInstall.LibraryFileName);
        Assert.Contains($"Installed {library}\n", output, StringComparison.Ordinal);
        Assert.True(File.Exists(library));
        Assert.StartsWith("nvhdr: note: XDG_DATA_HOME is 'share', a relative path: the Vulkan loader looks for layers under it as it is", error, StringComparison.Ordinal);
        Assert.Contains("anything, even 0 or nothing, keeps it off", output, StringComparison.Ordinal);
    }

    [Fact]
    public void A_layer_that_is_not_there_is_an_ordinary_failure()
    {
        var machine = new FakeMachine();
        var (exit, output, error) = machine.Invoke("install", "--layer", Path.Combine(machine.Scratch, "nowhere.so"));
        Assert.Equal(1, exit);
        Assert.Equal("", output);
        Assert.EndsWith("nowhere.so is not there.\n", error, StringComparison.Ordinal);

        // Not given and not beside the program or in a checkout (the made-up base directory is in neither).
        (exit, _, error) = machine.Invoke("install");
        Assert.Equal(1, exit);
        Assert.Contains("was not found beside nvhdr or in a checkout's artifacts", error, StringComparison.Ordinal);
        Assert.False(File.Exists(machine.InstalledManifest));
    }

    [Fact]
    public void The_layer_is_found_beside_the_program_or_in_its_checkout()
    {
        var machine = new FakeMachine();
        Assert.Null(InstallCommand.FindLayer(machine.BaseDirectory));

        // A checkout: the solution file above the program, the published layer under artifacts.
        var root = Path.Combine(machine.Scratch, "checkout");
        var bin = Path.Combine(root, "artifacts", "publish", "NvHdrVk.Cli", "release_linux-x64");
        var published = Path.Combine(root, "artifacts", "publish", "NvHdrVk.Layer", "release_linux-x64", LayerInstall.LibraryFileName);
        Directory.CreateDirectory(bin);
        File.WriteAllText(Path.Combine(root, "NvHdrVk.slnx"), "");
        Assert.Null(InstallCommand.FindLayer(bin)); // a checkout, but the layer is not built
        Directory.CreateDirectory(Path.GetDirectoryName(published)!);
        File.WriteAllText(published, "");
        Assert.Equal(published, InstallCommand.FindLayer(bin));

        // A release: beside the program, which wins.
        var beside = Path.Combine(bin, LayerInstall.LibraryFileName);
        File.WriteAllText(beside, "");
        Assert.Equal(beside, InstallCommand.FindLayer(bin));
    }

    [Fact]
    public void Without_a_home_directory_nothing_is_attempted()
    {
        var machine = new FakeMachine();
        machine.Environment.Remove("XDG_DATA_HOME");
        machine.Environment.Remove("HOME");
        var (exit, _, error) = machine.Invoke("install", "--layer", MakeLayer(machine));
        Assert.Equal(1, exit);
        Assert.Contains("nowhere to install to", error, StringComparison.Ordinal);
        (exit, _, error) = machine.Invoke("uninstall");
        Assert.Equal(1, exit);
        Assert.Contains("nothing installed to remove", error, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("install", "extra")]
    [InlineData("install", "--game", "x")]
    [InlineData("uninstall", "extra")]
    [InlineData("uninstall", "--layer", "x")]
    public void Arguments_the_commands_do_not_take_are_refused(params string[] args)
    {
        var machine = new FakeMachine();
        var (exit, _, error) = machine.Invoke(args);
        Assert.Equal(2, exit);
        Assert.Contains("Run 'nvhdr --help' for usage.", error, StringComparison.Ordinal);
        Assert.False(File.Exists(machine.InstalledManifest));
    }

    /// <summary>A directory in the way of the library is reported in a sentence, not as an internal error.</summary>
    [Fact]
    public void A_target_that_cannot_be_written_is_an_ordinary_failure()
    {
        var machine = new FakeMachine();
        Directory.CreateDirectory(machine.InstalledLibrary);
        File.WriteAllText(Path.Combine(machine.InstalledLibrary, "in-the-way"), "");
        var (exit, _, error) = machine.Invoke("install", "--layer", MakeLayer(machine));
        Assert.Equal(1, exit);
        Assert.StartsWith("nvhdr: could not install: ", error, StringComparison.Ordinal);
        Assert.DoesNotContain("internal error", error, StringComparison.Ordinal);
    }

    /// <summary>The template is the one in native/layer, and what it says agrees with what install and the loader need.</summary>
    [Fact]
    public void The_manifest_template_describes_this_layer()
    {
        var template = InstallCommand.ManifestTemplate();
        Assert.Contains(LayerInstall.LibraryPathPlaceholder, template, StringComparison.Ordinal);

        // A path that is absolute on the machine the test runs on (the Windows runner has no "/home").
        var library = Path.Combine(Path.GetTempPath(), LayerInstall.LibraryFileName);
        using var document = System.Text.Json.JsonDocument.Parse(LayerInstall.RenderManifest(template, library));
        var layer = document.RootElement.GetProperty("layer");
        Assert.Equal("1.2.1", document.RootElement.GetProperty("file_format_version").GetString()); // the first with library_arch
        Assert.Equal(LayerInstall.LayerName, layer.GetProperty("name").GetString());
        Assert.Equal("GLOBAL", layer.GetProperty("type").GetString());
        Assert.Equal("64", layer.GetProperty("library_arch").GetString());
        Assert.Equal("1", layer.GetProperty("enable_environment").GetProperty(LayerInstall.EnableVariable).GetString());
        Assert.Equal("1", layer.GetProperty("disable_environment").GetProperty(LayerInstall.DisableVariable).GetString());
        Assert.Equal("vkNegotiateLoaderLayerInterfaceVersion", layer.GetProperty("functions").GetProperty("vkNegotiateLoaderLayerInterfaceVersion").GetString());

        // The loader leaves out an implicit layer whose version is below the one an application asks for.
        Assert.StartsWith("1.4.", layer.GetProperty("api_version").GetString(), StringComparison.Ordinal);
    }

    /// <summary>
    /// An SDK as NVIDIA's download leaves it, in small: libraries named through links, a feature with NGX's part
    /// beside its own, a licence, and a great deal that TrueHDR never loads. Real files, which are what gets copied,
    /// and the machine's own view of them, which is what the search for an SDK asks. <paramref name="released"/> puts
    /// the feature where a release has it, under <c>VideoFX/features</c>.
    /// </summary>
    private static string MakeSdk(FakeMachine machine, string name = "sdk-download", string mark = "", bool released = false)
    {
        var root = Path.Combine(machine.Scratch, name);
        string[] feature = released ? ["VideoFX", "features", "nvvfxtruehdr"] : ["nvvfxtruehdr"];
        void Write(string content, params string[] parts)
        {
            var path = Path.Combine([root, .. parts]);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, content + mark);
            machine.Files[path] = content + mark;
        }

        void Linked(string content, string version, params string[] parts)
        {
            Write(content, [.. parts[..^1], parts[^1] + version]);
            var link = Path.Combine([root, .. parts]);
            File.Delete(link);
            File.CreateSymbolicLink(link, parts[^1] + version);
            machine.Files[link] = content + mark;
        }

        foreach (var library in SdkSubset.CoreLibraries)
        {
            Linked("core " + library, ".1.3.0", "VideoFX", "lib", library);
        }

        foreach (var library in SdkSubset.RuntimeLibraries)
        {
            Linked("runtime " + library, ".8.90", "VideoFX", "external", "cuda", "lib", library);
        }

        Write("not loaded", "VideoFX", "lib", "libVideoFXTriton.so");
        Write("not loaded", "VideoFX", "external", "cuda", "lib", "libcufft.so.11");
        Write("a manual", "VideoFX", "share", "guide.pdf");
        Write("the feature", [.. feature, "lib", "libnvVFXTrueHDR.so"]);
        Write("ngx's part", [.. feature, "lib", "libnvidia-ngx-truehdr.so.1.2.3"]);
        Write("not a library", [.. feature, "lib", "notes.txt"]);
        Write("#define NVVFXTRUEHDR_VERSION \"1.3.0.0\"\n", [.. feature, "include", "nvVFXTrueHDR.h"]);
        Write("NVIDIA's terms", [.. feature, "license", "licence.txt"]);
        return root;
    }

    private static string InstalledSdk(FakeMachine machine) => Path.Combine(machine.DataHome, "nv-hdr-vk", "sdk");

    private static string[] FilesUnder(string directory) =>
        [.. Directory.GetFiles(directory, "*", SearchOption.AllDirectories).Select(f => Path.GetRelativePath(directory, f)).Order(StringComparer.Ordinal)];

    [Fact]
    public void Install_copies_what_truehdr_loads_of_the_sdk_and_nothing_else_of_it()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        var machine = new FakeMachine();
        var built = MakeLayer(machine);
        var sdk = MakeSdk(machine);
        var (exit, output, error) = machine.Invoke("install", "--layer", built, "--sdk", sdk);
        Assert.Equal((0, ""), (exit, error));
        var copy = InstalledSdk(machine);
        Assert.Contains($"Installed {copy} (NVIDIA's VFX SDK, the 15 files TrueHDR loads, 0 MiB, from {Path.Combine(sdk, "VideoFX")})\n", output, StringComparison.Ordinal);

        // Each library under the name it is loaded by, with the bytes of the file that name led to; no links.
        string[] expected =
        [
            SdkSubset.MarkerFileName,
            .. SdkSubset.RuntimeLibraries.Select(l => Path.Combine("VideoFX", "external", "cuda", "lib", l)),
            .. SdkSubset.CoreLibraries.Select(l => Path.Combine("VideoFX", "lib", l)),
            Path.Combine(SdkSubset.FeatureDirectory, "include", "nvVFXTrueHDR.h"),
            Path.Combine(SdkSubset.FeatureDirectory, "lib", "libnvVFXTrueHDR.so"),
            Path.Combine(SdkSubset.FeatureDirectory, "lib", "libnvidia-ngx-truehdr.so.1.2.3"),
            Path.Combine(SdkSubset.FeatureDirectory, "license", "licence.txt"),
        ];
        Assert.Equal(expected.Order(StringComparer.Ordinal), FilesUnder(copy));
        Assert.All(FilesUnder(copy), f => Assert.Null(new FileInfo(Path.Combine(copy, f)).LinkTarget));
        Assert.Equal("runtime libcudart.so.12", File.ReadAllText(Path.Combine(copy, "VideoFX", "external", "cuda", "lib", "libcudart.so.12")));
        Assert.Equal("core libVideoFX.so", File.ReadAllText(Path.Combine(copy, "VideoFX", "lib", "libVideoFX.so")));
        Assert.Equal(["sdk"], Directory.GetDirectories(Path.GetDirectoryName(copy)!).Select(Path.GetFileName));

        // It is an SDK where the search for one looks third, laid out as the search accepts.
        Assert.NotNull(SdkLocator.Find(null, null, copy, null, File.Exists).Location);
        Assert.Equal(SdkSource.Installed, SdkLocator.Find(null, null, copy, null, File.Exists).Location!.Source);

        // Again, with nothing changed: 108 MiB are not copied for nothing.
        var stamp = File.GetLastWriteTimeUtc(Path.Combine(copy, SdkSubset.MarkerFileName));
        (exit, output, _) = machine.Invoke("install", "--layer", built, "--sdk", sdk);
        Assert.Equal(0, exit);
        Assert.Contains($"Up to date: {copy} ", output, StringComparison.Ordinal);
        Assert.Equal(stamp, File.GetLastWriteTimeUtc(Path.Combine(copy, SdkSubset.MarkerFileName)));

        // A newer SDK replaces the copy whole.
        var newer = MakeSdk(machine, "sdk-newer", " 1.4");
        (exit, output, _) = machine.Invoke("install", "--layer", built, "--sdk", newer);
        Assert.Equal(0, exit);
        Assert.Contains($"Installed {copy} ", output, StringComparison.Ordinal);
        Assert.Equal("the feature 1.4", File.ReadAllText(Path.Combine(copy, SdkSubset.FeatureDirectory, "lib", "libnvVFXTrueHDR.so")));
        Assert.Equal(expected.Order(StringComparer.Ordinal), FilesUnder(copy));
        Assert.Equal(["sdk"], Directory.GetDirectories(Path.GetDirectoryName(copy)!).Select(Path.GetFileName));

        // And uninstalling takes it away with the rest.
        (exit, output, _) = machine.Invoke("uninstall");
        Assert.Equal(0, exit);
        Assert.Contains($"Removed {copy}\n", output, StringComparison.Ordinal);
        Assert.False(Directory.Exists(Path.GetDirectoryName(copy)));
    }

    [Fact]
    public void A_release_installs_the_sdk_it_includes_once_nvidias_terms_for_it_are_accepted()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        var machine = new FakeMachine();
        var built = MakeLayer(machine);
        var bundled = MakeSdk(machine, Path.Combine("bin", InstallCommand.BundledSdkName), released: true);
        var terms = Path.Combine(bundled, SdkSubset.FeatureDirectory, "license");

        // Run by a script, without the switch: nothing is installed, and what to do is said.
        var (exit, output, error) = machine.Invoke("install", "--layer", built);
        Assert.Equal(1, exit);
        Assert.Contains($"  {terms}\n", output, StringComparison.Ordinal);
        Assert.DoesNotContain("[y/N]", output, StringComparison.Ordinal);
        Assert.Contains("run 'nvhdr install --accept-nvidia-license'. Nothing was installed.", error, StringComparison.Ordinal);
        Assert.False(File.Exists(machine.InstalledLibrary));
        Assert.False(Directory.Exists(InstalledSdk(machine)));

        // At a terminal it is asked, and anything but yes is no, the end of the input too.
        foreach (var answers in new string[][] { ["n"], [""], ["maybe"], [] })
        {
            machine.Answers = new(answers);
            (exit, output, error) = machine.Invoke("install", "--layer", built);
            Assert.Equal(1, exit);
            Assert.Contains($"  {terms}\nDo you accept NVIDIA's licence terms? [y/N] ", output, StringComparison.Ordinal);
            Assert.Equal("nvhdr: NVIDIA's licence terms were not accepted, so nothing was installed.\n", error);
            Assert.False(File.Exists(machine.InstalledLibrary));
            Assert.False(Directory.Exists(InstalledSdk(machine)));
        }

        // Yes: the layer, and what TrueHDR loads of the SDK, with NVIDIA's terms.
        machine.Answers = new([" Yes "]);
        (exit, output, error) = machine.Invoke("install", "--layer", built);
        Assert.Equal((0, ""), (exit, error));
        Assert.True(File.Exists(machine.InstalledLibrary));
        Assert.Contains($"Installed {InstalledSdk(machine)} (NVIDIA's VFX SDK, the 15 files TrueHDR loads, 0 MiB, from {Path.Combine(bundled, "VideoFX")})\n", output, StringComparison.Ordinal);
        Assert.Equal("the feature", File.ReadAllText(Path.Combine(InstalledSdk(machine), SdkSubset.FeatureDirectory, "lib", "libnvVFXTrueHDR.so")));
        Assert.Equal("NVIDIA's terms", File.ReadAllText(Path.Combine(InstalledSdk(machine), SdkSubset.FeatureDirectory, "license", "licence.txt")));
        Assert.Contains("NVIDIA's licence terms apply to these files", File.ReadAllText(Path.Combine(InstalledSdk(machine), SdkSubset.MarkerFileName)), StringComparison.Ordinal);

        // Run from the installed copy, beside the SDK an install made, it is not asked again: that copy is kept.
        machine.BaseDirectory = Path.Combine(machine.DataHome, "nv-hdr-vk");
        machine.Answers = new();
        (exit, output, error) = machine.Invoke("install", "--layer", built);
        Assert.Equal((0, ""), (exit, error));
        Assert.DoesNotContain("[y/N]", output, StringComparison.Ordinal);
        Assert.Contains($"Kept: {InstalledSdk(machine)}, the copy", output, StringComparison.Ordinal);
        machine.BaseDirectory = Path.Combine(machine.Scratch, "bin");

        // With the switch it is not asked, at a terminal either.
        machine.Answers = new(["n"]);
        (exit, output, error) = machine.Invoke("install", "--layer", built, "--accept-nvidia-license");
        Assert.Equal((0, ""), (exit, error));
        Assert.DoesNotContain("[y/N]", output, StringComparison.Ordinal);
        Assert.Contains($"Up to date: {InstalledSdk(machine)} ", output, StringComparison.Ordinal);
        Assert.Single(machine.Answers);

        // Without the SDK, or with another, the release's is not installed and nothing is asked.
        machine.Answers = new();
        (exit, output, _) = machine.Invoke("install", "--layer", built, "--no-sdk");
        Assert.Equal(0, exit);
        Assert.DoesNotContain("NVIDIA", output, StringComparison.Ordinal);
        var other = MakeSdk(machine, "sdk-other", " other");
        (exit, output, error) = machine.Invoke("install", "--layer", built, "--sdk", other);
        Assert.Equal((0, ""), (exit, error));
        Assert.DoesNotContain("[y/N]", output, StringComparison.Ordinal);
        Assert.Contains($"Installed {InstalledSdk(machine)} (NVIDIA's VFX SDK, the 15 files TrueHDR loads, 0 MiB, from {Path.Combine(other, "VideoFX")})\n", output, StringComparison.Ordinal);

        // A release whose SDK has lost a file says so, asks nothing, and keeps the copy there is.
        var lost = Path.Combine(bundled, "VideoFX", "lib", "libVideoFX.so");
        File.Delete(lost);
        machine.Files.Remove(lost);
        (exit, output, error) = machine.Invoke("install", "--layer", built);
        Assert.Equal(0, exit);
        Assert.StartsWith($"nvhdr: note: {bundled}, the SDK this release includes, is not usable (", error, StringComparison.Ordinal);
        Assert.DoesNotContain("[y/N]", output, StringComparison.Ordinal);
        Assert.Contains($"Kept: {InstalledSdk(machine)}, the copy", output, StringComparison.Ordinal);
    }

    [Fact]
    public void Without_an_sdk_of_its_own_install_takes_the_sdk_that_is_found_or_keeps_the_copy_there_is()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        // None anywhere: the layer is installed all the same, and what to do is said.
        var machine = new FakeMachine();
        var built = MakeLayer(machine);
        var (exit, output, error) = machine.Invoke("install", "--layer", built);
        Assert.Equal(1, exit);
        Assert.True(File.Exists(machine.InstalledLibrary));
        Assert.Contains("NVIDIA's VFX SDK, which TrueHDR is part of, was not found", error, StringComparison.Ordinal);
        Assert.Contains("nvhdr install --sdk <directory>", error, StringComparison.Ordinal);
        Assert.DoesNotContain("[y/N]", output, StringComparison.Ordinal);
        Assert.False(Directory.Exists(InstalledSdk(machine)));

        // Found as a game would find it: through NV_HDR_VK_SDK here.
        machine.Environment["NV_HDR_VK_SDK"] = MakeSdk(machine);
        (exit, output, error) = machine.Invoke("install", "--layer", built);
        Assert.Equal((0, ""), (exit, error));
        Assert.Contains($"Installed {InstalledSdk(machine)} ", output, StringComparison.Ordinal);

        // With the SDK gone from where it was, the copy is what there is, and it stays.
        machine.Environment.Remove("NV_HDR_VK_SDK");
        (exit, output, _) = machine.Invoke("install", "--layer", built);
        Assert.Equal(0, exit);
        Assert.Contains($"Kept: {InstalledSdk(machine)}, the copy", output, StringComparison.Ordinal);

        // A place the user named that is no SDK is said, not passed over in silence for the copy.
        machine.Environment["NV_HDR_VK_SDK"] = Path.Combine(machine.Scratch, "typo");
        (exit, output, error) = machine.Invoke("install", "--layer", built);
        Assert.Equal(0, exit);
        Assert.Contains($"nvhdr: note: {Path.Combine(machine.Scratch, "typo")} (from the NV_HDR_VK_SDK environment variable) is not a usable SDK: ", error, StringComparison.Ordinal);
        Assert.Contains($"Kept: {InstalledSdk(machine)}, the copy", output, StringComparison.Ordinal);
        machine.Environment.Remove("NV_HDR_VK_SDK");

        // A copy that has lost a file is no use to the layer, and is said not to be.
        File.Delete(Path.Combine(InstalledSdk(machine), "VideoFX", "lib", "libVideoFX.so"));
        (exit, output, error) = machine.Invoke("install", "--layer", built);
        Assert.Equal(1, exit);
        Assert.Contains($"The copy of NVIDIA's VFX SDK an earlier install made, {InstalledSdk(machine)}, is not usable (", output, StringComparison.Ordinal);
        Assert.Contains("was not found", error, StringComparison.Ordinal);

        // Asked not to: not a word about it, and nothing done.
        Directory.Delete(InstalledSdk(machine), recursive: true);
        machine.Environment["NV_HDR_VK_SDK"] = Path.Combine(machine.Scratch, "sdk-download");
        (exit, output, _) = machine.Invoke("install", "--layer", built, "--no-sdk");
        Assert.Equal(0, exit);
        Assert.DoesNotContain("SDK", output, StringComparison.Ordinal);
        Assert.False(Directory.Exists(InstalledSdk(machine)));
        Assert.Equal(2, machine.Invoke("install", "--layer", built, "--no-sdk", "--sdk", "/somewhere").Exit);
    }

    [Fact]
    public void A_directory_that_is_not_an_sdk_fails_the_install_that_named_it_with_the_layer_installed()
    {
        var machine = new FakeMachine();
        var built = MakeLayer(machine);
        var empty = Path.Combine(machine.Scratch, "not-an-sdk");
        Directory.CreateDirectory(empty);
        var (exit, output, error) = machine.Invoke("install", "--layer", built, "--sdk", empty);
        Assert.Equal(1, exit);
        Assert.StartsWith($"nvhdr: {empty} is not a usable NVIDIA VFX SDK: ", error, StringComparison.Ordinal);
        Assert.Contains($"Installed {machine.InstalledLibrary}\n", output, StringComparison.Ordinal);
        Assert.False(Directory.Exists(InstalledSdk(machine)));
    }

    [Fact]
    public void An_sdk_somebody_put_where_the_copy_goes_is_theirs_to_keep()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        var machine = new FakeMachine();
        var built = MakeLayer(machine);
        var sdk = MakeSdk(machine);
        var theirs = Path.Combine(InstalledSdk(machine), "VideoFX", "share", "guide.pdf");
        Directory.CreateDirectory(Path.GetDirectoryName(theirs)!);
        File.WriteAllText(theirs, "a whole SDK, unpacked by hand");

        var (exit, output, _) = machine.Invoke("install", "--layer", built, "--sdk", sdk);
        Assert.Equal(0, exit);
        Assert.Contains($"Kept: {InstalledSdk(machine)}, which 'nvhdr install' did not make.", output, StringComparison.Ordinal);
        Assert.Equal([Path.Combine("VideoFX", "share", "guide.pdf")], FilesUnder(InstalledSdk(machine)));

        // With no SDK found it is kept all the same, and the install says it is no SDK.
        (exit, output, _) = machine.Invoke("install", "--layer", built);
        Assert.Equal(1, exit);
        Assert.Contains($"Kept: {InstalledSdk(machine)}, which 'nvhdr install' did not make, though it is not a usable SDK (", output, StringComparison.Ordinal);
        Assert.Equal([Path.Combine("VideoFX", "share", "guide.pdf")], FilesUnder(InstalledSdk(machine)));

        (exit, output, _) = machine.Invoke("uninstall");
        Assert.Equal(0, exit);
        Assert.Contains($"Kept: {InstalledSdk(machine)}, which 'nvhdr install' did not make.", output, StringComparison.Ordinal);
        Assert.True(File.Exists(theirs));
    }

    [Fact]
    public void One_nvhdr_at_a_time_installs_the_sdk_and_uninstalling_takes_the_lock_file_away()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        var machine = new FakeMachine();
        var built = MakeLayer(machine);
        var sdk = MakeSdk(machine);
        var cache = Path.Combine(machine.CacheHome, "nv-hdr-vk");
        var lockFile = Path.Combine(cache, InstallCommand.SdkLockFileName);

        // Another nvhdr installing the SDK: this one installs the layer, and leaves the SDK to it.
        Directory.CreateDirectory(cache);
        using (new FileStream(lockFile, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None))
        {
            var (exit, _, error) = machine.Invoke("install", "--layer", built, "--sdk", sdk);
            Assert.Equal(1, exit);
            Assert.True(File.Exists(machine.InstalledLibrary));
            Assert.Contains("another nvhdr is installing NVIDIA's SDK now", error, StringComparison.Ordinal);
            Assert.False(Directory.Exists(InstalledSdk(machine)));

            // Nor does uninstalling take the lock file from under it.
            Assert.Equal(0, machine.Invoke("uninstall").Exit);
            Assert.True(File.Exists(lockFile));
        }

        // Once it has finished this one installs the SDK, and uninstalling takes the lock file away with the cache.
        Assert.Equal(0, machine.Invoke("install", "--layer", built, "--sdk", sdk).Exit);
        Assert.True(Directory.Exists(InstalledSdk(machine)));
        Assert.True(File.Exists(lockFile));
        Assert.Equal(0, machine.Invoke("uninstall").Exit);
        Assert.False(Directory.Exists(cache));
    }

    [Fact]
    public void What_an_interrupted_copy_left_is_cleared_away_by_the_next_and_by_uninstalling()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        var machine = new FakeMachine();
        var built = MakeLayer(machine);
        var sdk = MakeSdk(machine);
        var staging = InstalledSdk(machine) + InstallCommand.TemporarySuffix;
        Directory.CreateDirectory(Path.Combine(staging, "VideoFX", "lib"));
        File.WriteAllText(Path.Combine(staging, "VideoFX", "lib", "libVideoFX.so"), "half of it");
        Assert.Equal(0, machine.Invoke("install", "--layer", built, "--sdk", sdk).Exit);
        Assert.False(Directory.Exists(staging));
        Assert.Equal("core libVideoFX.so", File.ReadAllText(Path.Combine(InstalledSdk(machine), "VideoFX", "lib", "libVideoFX.so")));

        Directory.CreateDirectory(staging);
        Directory.CreateDirectory(InstalledSdk(machine) + ".old");
        Assert.Equal(0, machine.Invoke("uninstall").Exit);
        Assert.False(Directory.Exists(Path.Combine(machine.DataHome, "nv-hdr-vk")));
    }
}
