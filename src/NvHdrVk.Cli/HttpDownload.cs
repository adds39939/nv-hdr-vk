namespace NvHdrVk.Cli;

/// <summary>A file downloaded over HTTPS, for NVIDIA's wheel (<see cref="SdkWheel"/>).</summary>
internal static class HttpDownload
{
    /// <summary>How long a download may go without a byte arriving before it is given up: the connection is gone.</summary>
    public static readonly TimeSpan IdleLimit = TimeSpan.FromMinutes(1);

    /// <summary>
    /// Downloads <paramref name="url"/> to a new file at <paramref name="path"/>, of at most <paramref name="maxBytes"/>.
    /// Returns null when it was downloaded, else why not; what was written of a download that failed is left for the
    /// caller to remove. A download that goes <paramref name="idle"/> (<see cref="IdleLimit"/>) without a byte, from
    /// asking to the end, is given up, so one whose connection dropped ends rather than waiting for ever. How far it
    /// has got is shown on the terminal, when standard error is one. The client says only that it is nvhdr.
    /// </summary>
    public static string? ToFile(string url, string path, long maxBytes, TimeSpan? idle = null)
    {
        var limit = idle ?? IdleLimit;
        var progress = !Console.IsErrorRedirected;
        var shown = -1;
        using var quiet = new CancellationTokenSource();
        try
        {
            // HttpClient's own timeout ends at the response's headers: the idle limit covers the body too.
            using var client = new HttpClient { Timeout = Timeout.InfiniteTimeSpan };
            client.DefaultRequestHeaders.UserAgent.ParseAdd("nvhdr");
            using var request = new HttpRequestMessage(HttpMethod.Get, url);
            quiet.CancelAfter(limit);
            using var response = client.Send(request, HttpCompletionOption.ResponseHeadersRead, quiet.Token);
            if (!response.IsSuccessStatusCode)
            {
                return $"the server answered {(int)response.StatusCode} {response.ReasonPhrase}";
            }

            var total = response.Content.Headers.ContentLength ?? 0;
            if (total > maxBytes)
            {
                return $"it is {total} bytes, more than the {maxBytes} it should be";
            }

            using var from = response.Content.ReadAsStream(quiet.Token);
            using var to = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None, bufferSize: 1 << 16);
            var buffer = new byte[1 << 20];
            long done = 0;
            while (true)
            {
                quiet.CancelAfter(limit);
                var read = from.ReadAsync(buffer, quiet.Token).AsTask().GetAwaiter().GetResult();
                if (read == 0)
                {
                    break;
                }

                done += read;
                if (done > maxBytes)
                {
                    return $"it went on past the {maxBytes} bytes it should be";
                }

                to.Write(buffer, 0, read);
                if (progress && total > 0 && (int)(done * 100 / total) is var percent && percent != shown)
                {
                    shown = percent;
                    Console.Error.Write($"\r  {done >> 20} of {total >> 20} MiB ({percent}%)");
                }
            }

            return null;
        }
        catch (OperationCanceledException) when (quiet.IsCancellationRequested)
        {
            return $"nothing arrived from it for {limit.TotalSeconds:0} seconds";
        }
        catch (Exception e) when (e is HttpRequestException or IOException or UnauthorizedAccessException or NotSupportedException or InvalidOperationException)
        {
            return e.InnerException is { } inner ? $"{e.Message} ({inner.Message})" : e.Message;
        }
        finally
        {
            if (shown >= 0)
            {
                Console.Error.WriteLine();
            }
        }
    }
}
