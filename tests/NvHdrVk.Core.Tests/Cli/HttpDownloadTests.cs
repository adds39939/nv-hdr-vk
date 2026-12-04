using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text;
using NvHdrVk.Cli;

namespace NvHdrVk.Core.Tests.Cli;

/// <summary>
/// The download nvhdr does of NVIDIA's wheel, from a server on the loopback that answers one request as it is told
/// to: what is written, and what is said when the server answers otherwise, sends too much, or goes quiet.
/// </summary>
public sealed class HttpDownloadTests : IDisposable
{
    private readonly string _directory = Directory.CreateTempSubdirectory("nvhdr-download-").FullName;

    public void Dispose() => Directory.Delete(_directory, recursive: true);

    private string File_ => Path.Combine(_directory, "nvidia_vfx.whl");

    /// <summary>Answers one connection with <paramref name="response"/>, then holds it open when told to, until disposed.</summary>
    private sealed class OneAnswer : IDisposable
    {
        private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
        private readonly ManualResetEventSlim _letGo = new();
        private readonly Task _answering;

        public OneAnswer(string head, string body = "", bool holdOpen = false)
        {
            _listener.Start();
            Url = $"http://127.0.0.1:{((IPEndPoint)_listener.LocalEndpoint).Port}/nvidia_vfx.whl";
            var response = Encoding.ASCII.GetBytes(head.Replace("\n", "\r\n", StringComparison.Ordinal) + "\r\n" + body);
            _answering = Task.Run(() =>
            {
                using var client = _listener.AcceptTcpClient();
                using var stream = client.GetStream();
                var request = new StringBuilder();
                var one = new byte[1];
                while (!request.ToString().EndsWith("\r\n\r\n", StringComparison.Ordinal) && stream.Read(one) == 1)
                {
                    request.Append((char)one[0]);
                }

                stream.Write(response);
                stream.Flush();
                if (holdOpen)
                {
                    _letGo.Wait(TimeSpan.FromSeconds(30));
                }
            });
        }

        public string Url { get; }

        public void Dispose()
        {
            _letGo.Set();
            _listener.Stop();
            try
            {
                _answering.Wait(TimeSpan.FromSeconds(30));
            }
            catch (AggregateException)
            {
                // The client went first.
            }

            _letGo.Dispose();
        }
    }

    [Fact]
    public void What_the_server_sends_is_written_to_a_new_file()
    {
        using var server = new OneAnswer("HTTP/1.1 200 OK\nContent-Length: 11\nConnection: close\n", "hello wheel");
        Assert.Null(HttpDownload.ToFile(server.Url, File_, 100));
        Assert.Equal("hello wheel", File.ReadAllText(File_));
    }

    [Fact]
    public void A_server_that_says_no_is_quoted()
    {
        using var server = new OneAnswer("HTTP/1.1 404 Not Found\nContent-Length: 0\nConnection: close\n");
        Assert.Equal("the server answered 404 Not Found", HttpDownload.ToFile(server.Url, File_, 100));
        Assert.False(File.Exists(File_));
    }

    [Fact]
    public void More_than_the_file_should_be_is_refused_whether_it_says_so_first_or_not()
    {
        using (var server = new OneAnswer("HTTP/1.1 200 OK\nContent-Length: 100\nConnection: close\n", new string('x', 100)))
        {
            Assert.Equal("it is 100 bytes, more than the 10 it should be", HttpDownload.ToFile(server.Url, File_, 10));
            Assert.False(File.Exists(File_));
        }

        // No length given: read up to the limit, and no further.
        using (var server = new OneAnswer("HTTP/1.1 200 OK\nConnection: close\n", new string('x', 100)))
        {
            Assert.Equal("it went on past the 10 bytes it should be", HttpDownload.ToFile(server.Url, File_, 10));
            Assert.True(new FileInfo(File_).Length <= 10);
        }
    }

    [Fact]
    public void A_download_that_goes_quiet_is_given_up_and_one_cut_short_says_so()
    {
        // Headers and a little of the body, then nothing, with the connection open: what a dropped line looks like.
        using (var server = new OneAnswer("HTTP/1.1 200 OK\nContent-Length: 100\n", "12345", holdOpen: true))
        {
            var clock = Stopwatch.StartNew();
            Assert.Equal("nothing arrived from it for 1 seconds", HttpDownload.ToFile(server.Url, File_, 100, TimeSpan.FromSeconds(1)));
            Assert.InRange(clock.Elapsed, TimeSpan.FromSeconds(0.9), TimeSpan.FromSeconds(20));
        }

        // Closed before the length it gave.
        File.Delete(File_);
        using (var server = new OneAnswer("HTTP/1.1 200 OK\nContent-Length: 100\nConnection: close\n", "12345"))
        {
            Assert.NotNull(HttpDownload.ToFile(server.Url, File_, 100));
        }
    }

    [Fact]
    public void A_file_that_is_there_already_is_not_written_over()
    {
        File.WriteAllText(File_, "mine");
        using var server = new OneAnswer("HTTP/1.1 200 OK\nContent-Length: 11\nConnection: close\n", "hello wheel");
        Assert.NotNull(HttpDownload.ToFile(server.Url, File_, 100));
        Assert.Equal("mine", File.ReadAllText(File_));
    }
}
