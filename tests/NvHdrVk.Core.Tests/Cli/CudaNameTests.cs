using NvHdrVk.Cli;

namespace NvHdrVk.Core.Tests.Cli;

/// <summary>
/// The parts of giving NVIDIA's feature its <c>libcuda.so</c> that need no container: which file the driver's library
/// is, where the link to it goes and how it is made, and what uninstalling takes away. Starting again with the link in
/// reach needs nvhdr itself and a place without <c>libcuda.so</c>: that the builder then works inside the Steam
/// Runtime is tried on the GPU, in NvHdrVk.Layer.Tests (<c>ProtonTests</c>).
/// </summary>
public class CudaNameTests
{
    private const string Maps =
        """
        55d0c8a00000-55d0c8a01000 r--p 00000000 103:02 9437350                   /home/u/.local/share/nv-hdr-vk/nvhdr
        7f1c2c000000-7f1c2c021000 rw-p 00000000 00:00 0 
        7f1c30000000-7f1c30400000 r-xp 00000000 00:2e 31337                      /run/host/usr/lib/libcudadebugger.so.620.70.06
        7f1c34000000-7f1c36000000 r--p 00000000 00:2e 4242                       /run/host/usr/lib/libcuda.so.620.70.06
        7f1c36000000-7f1c3a000000 r-xp 02000000 00:2e 4242                       /run/host/usr/lib/libcuda.so.620.70.06
        7f1c40000000-7f1c40001000 r--p 00000000 00:2e 77                         /sdk/VideoFX/external/cuda/lib/libcudart.so.12
        7ffd2a5f0000-7ffd2a611000 rw-p 00000000 00:00 0                          [stack]
        """;

    [Fact]
    public void The_drivers_library_is_found_among_what_is_mapped_by_the_file_it_really_is()
    {
        Assert.Equal("/run/host/usr/lib/libcuda.so.620.70.06", CudaName.MappedFile(Maps, CudaName.Unversioned));
        Assert.Equal("/sdk/VideoFX/external/cuda/lib/libcudart.so.12", CudaName.MappedFile(Maps, "libcudart.so"));
        Assert.Null(CudaName.MappedFile(Maps, "libnvidia-ngx.so"));
        Assert.Null(CudaName.MappedFile("", CudaName.Unversioned));
    }

    [Theory]
    [InlineData("7f00-7f01 r--p 00000000 00:2e 1 /usr/lib/libcuda.so", "/usr/lib/libcuda.so")]
    [InlineData("7f00-7f01 r--p 00000000 00:2e 1 /opt/my drivers/libcuda.so.1", "/opt/my drivers/libcuda.so.1")]
    [InlineData("7f00-7f01 r--p 00000000 00:2e 1 /usr/lib/libcuda.so.1 (deleted)", null)]
    [InlineData("7f00-7f01 r--p 00000000 00:2e 1 /usr/lib/libcuda.something", null)]
    [InlineData("7f00-7f01 r--p 00000000 00:2e 1 /usr/lib/libcuda.so/other.so", null)]
    [InlineData("7f00-7f01 r--p 00000000 00:2e 1 /usr/lib/notlibcuda.so.1", null)]
    public void A_mapped_file_is_the_library_only_by_its_own_name(string line, string? expected) =>
        Assert.Equal(expected, CudaName.MappedFile(line + "\n", CudaName.Unversioned));

    [Fact]
    public void Each_file_the_name_is_given_to_has_a_directory_of_its_own_in_the_cache()
    {
        var onTheDesktop = CudaName.DirectoryFor("/home/u/.cache/nv-hdr-vk", "/usr/lib/libcuda.so.620.70.06");
        var inTheContainer = CudaName.DirectoryFor("/home/u/.cache/nv-hdr-vk", "/run/host/usr/lib/libcuda.so.620.70.06");
        Assert.NotEqual(onTheDesktop, inTheContainer);
        Assert.Equal(onTheDesktop, CudaName.DirectoryFor("/home/u/.cache/nv-hdr-vk", "/usr/lib/libcuda.so.620.70.06"));
        Assert.Equal(Path.GetDirectoryName(Path.Combine("/home/u/.cache/nv-hdr-vk", CudaName.DirectoryName, "x")), Path.GetDirectoryName(onTheDesktop));
        Assert.Matches("^[0-9a-f]{8}$", Path.GetFileName(inTheContainer));
    }

    [Theory]
    [InlineData(null, "/c/names/1")]
    [InlineData("", "/c/names/1")]
    [InlineData("/usr/lib/pressure-vessel/overrides/lib/x86_64-linux-gnu/aliases:/a", "/c/names/1:/usr/lib/pressure-vessel/overrides/lib/x86_64-linux-gnu/aliases:/a")]
    public void The_links_directory_is_searched_before_what_was_searched_already(string? existing, string expected) =>
        Assert.Equal(expected, CudaName.SearchPath("/c/names/1", existing));

    [Theory]
    [InlineData("build-table", true)]
    [InlineData("truehdr-check", true)]
    [InlineData("convert", true)]
    [InlineData("bench", true)]
    [InlineData("doctor", false)]
    [InlineData("ctl", false)]
    [InlineData("settings", false)]
    [InlineData("install", false)]
    public void Only_the_commands_that_load_the_sdk_look_for_the_name(string command, bool loads) =>
        Assert.Equal(loads, CudaName.Loads(command));

    [Fact]
    public void The_link_is_made_once_left_when_it_is_right_and_made_anew_when_it_leads_elsewhere()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        var cache = Path.Combine(Path.GetTempPath(), "nvhdr-names-" + Guid.NewGuid().ToString("N"));
        try
        {
            const string Target = "/run/host/usr/lib/libcuda.so.620.70.06";
            var directory = CudaName.Link(cache, Target);
            var link = Path.Combine(directory, CudaName.Unversioned);
            Assert.Equal(CudaName.DirectoryFor(cache, Target), directory);
            Assert.Equal(Target, new FileInfo(link).LinkTarget);
            Assert.Equal([link], Directory.GetFileSystemEntries(directory));

            // Again: the same link, not a second one, and not one made over (its time stays).
            var made = new FileInfo(link).LastWriteTimeUtc;
            Assert.Equal(directory, CudaName.Link(cache, Target));
            Assert.Equal((Target, made), (new FileInfo(link).LinkTarget, new FileInfo(link).LastWriteTimeUtc));

            // Something else by that name there: a link to another file, or a file.
            File.Delete(link);
            File.CreateSymbolicLink(link, "/usr/lib/libcuda.so.1");
            Assert.Equal(directory, CudaName.Link(cache, Target));
            Assert.Equal(Target, new FileInfo(link).LinkTarget);
            File.Delete(link);
            File.WriteAllText(link, "not a library");
            Assert.Equal(directory, CudaName.Link(cache, Target));
            Assert.Equal(Target, new FileInfo(link).LinkTarget);

            // Another file the name is given to has its own.
            Assert.NotEqual(directory, CudaName.Link(cache, "/usr/lib/libcuda.so.620.70.06"));
            Assert.Equal(2, CudaName.RemoveAll(cache));
        }
        finally
        {
            if (Directory.Exists(cache))
            {
                Directory.Delete(cache, recursive: true);
            }
        }
    }

    [Fact]
    public void Uninstalling_takes_the_links_and_leaves_what_is_not_one()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        var cache = Path.Combine(Path.GetTempPath(), "nvhdr-names-" + Guid.NewGuid().ToString("N"));
        try
        {
            Assert.Equal(0, CudaName.RemoveAll(cache));

            var first = CudaName.DirectoryFor(cache, "/usr/lib/libcuda.so.1");
            var second = CudaName.DirectoryFor(cache, "/run/host/usr/lib/libcuda.so.1");
            Directory.CreateDirectory(first);
            Directory.CreateDirectory(second);
            File.CreateSymbolicLink(Path.Combine(first, CudaName.Unversioned), "/usr/lib/libcuda.so.1");
            File.CreateSymbolicLink(Path.Combine(second, CudaName.Unversioned), "/nowhere/libcuda.so.1");
            var theirs = Path.Combine(second, "notes.txt");
            File.WriteAllText(theirs, "mine");

            Assert.Equal(2, CudaName.RemoveAll(cache));
            Assert.False(Directory.Exists(first));
            Assert.Equal([theirs], Directory.GetFileSystemEntries(second));

            File.Delete(theirs);
            Assert.Equal(0, CudaName.RemoveAll(cache));
            Assert.False(Directory.Exists(Path.Combine(cache, CudaName.DirectoryName)));
            Assert.True(Directory.Exists(cache));
        }
        finally
        {
            if (Directory.Exists(cache))
            {
                Directory.Delete(cache, recursive: true);
            }
        }
    }
}
