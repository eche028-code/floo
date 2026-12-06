using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;

namespace Floo.Core.Update;

/// <summary>
/// Finds the newest Floo release and downloads its installer. Everything it hands back has
/// been checked: the description against the release key, the installer against the size
/// and SHA-256 in that description.
/// </summary>
public sealed class Updater(HttpClient http, UpdateSource source, IReadOnlyList<string> trustedKeys)
{
    private static readonly TimeSpan CheckTimeout = TimeSpan.FromSeconds(20);
    private static readonly TimeSpan DownloadTimeout = TimeSpan.FromMinutes(15);

    /// <summary>Checks GitHub with Floo's own release keys.</summary>
    public static Updater ForGitHub(HttpClient http) => new(http, UpdateSource.GitHub, ReleaseKeys.Trusted);

    public UpdateSource Source => source;

    /// <summary>An HTTP client for <see cref="Updater"/>: follows GitHub's redirects, says it is Floo.</summary>
    public static HttpClient CreateHttpClient()
    {
        var http = new HttpClient(new SocketsHttpHandler
        {
            AllowAutoRedirect = true,
            MaxAutomaticRedirections = 5,
            AutomaticDecompression = DecompressionMethods.All,
            ConnectTimeout = TimeSpan.FromSeconds(15),
        })
        {
            Timeout = Timeout.InfiniteTimeSpan,
        };
        http.DefaultRequestHeaders.UserAgent.Add(new ProductInfoHeaderValue("Floo", AppInfo.Version));
        return http;
    }

    /// <summary>The newest published release, signature checked.</summary>
    public async Task<ReleaseManifest> GetLatestAsync(CancellationToken cancellationToken)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(CheckTimeout);
        try
        {
            using var response = await http.GetAsync(source.Latest, HttpCompletionOption.ResponseHeadersRead, timeout.Token)
                .ConfigureAwait(false);
            if (response.StatusCode == HttpStatusCode.NotFound)
            {
                throw new UpdateException("No Floo release has been published on GitHub yet.");
            }

            if (!response.IsSuccessStatusCode)
            {
                throw new UpdateException($"GitHub answered {(int)response.StatusCode} {response.ReasonPhrase}.");
            }

            var envelope = await ReadLimitedAsync(response.Content, 64 * 1024, timeout.Token).ConfigureAwait(false);
            return ReleaseSignature.Verify(envelope, trustedKeys);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new UpdateException("GitHub did not answer in time.");
        }
        catch (HttpRequestException e)
        {
            throw new UpdateException($"Could not reach GitHub ({e.Message.TrimEnd('.')}).", e);
        }
    }

    /// <summary>
    /// Downloads the release's installer to <paramref name="path"/>, which must not exist yet.
    /// On any mismatch the file is deleted and an <see cref="UpdateException"/> thrown.
    /// </summary>
    /// <param name="progress">Percent done, reported as it changes.</param>
    public async Task DownloadAsync(ReleaseManifest release, string path, IProgress<int>? progress, CancellationToken cancellationToken)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(DownloadTimeout);
        var complete = false;
        try
        {
            using var response = await http.GetAsync(source.InstallerOf(release), HttpCompletionOption.ResponseHeadersRead, timeout.Token)
                .ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                throw new UpdateException($"GitHub answered {(int)response.StatusCode} {response.ReasonPhrase} for the installer.");
            }

            if (response.Content.Headers.ContentLength is { } announced && announced != release.Size)
            {
                throw new UpdateException("The installer on GitHub is not the size the signed release says.");
            }

            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            await using (var file = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None, 81920, useAsync: true))
            {
                await using var body = await response.Content.ReadAsStreamAsync(timeout.Token).ConfigureAwait(false);
                var buffer = new byte[81920];
                long total = 0;
                var lastPercent = -1;
                int read;
                while ((read = await body.ReadAsync(buffer, timeout.Token).ConfigureAwait(false)) > 0)
                {
                    total += read;
                    if (total > release.Size)
                    {
                        throw new UpdateException("The installer on GitHub is larger than the signed release says.");
                    }

                    hash.AppendData(buffer, 0, read);
                    await file.WriteAsync(buffer.AsMemory(0, read), timeout.Token).ConfigureAwait(false);
                    var percent = (int)(total * 100 / release.Size);
                    if (percent != lastPercent)
                    {
                        lastPercent = percent;
                        progress?.Report(percent);
                    }
                }

                if (total != release.Size)
                {
                    throw new UpdateException("The installer download stopped short.");
                }
            }

            if (Convert.ToHexStringLower(hash.GetHashAndReset()) != release.Sha256)
            {
                throw new UpdateException("The installer on GitHub does not match the signed release, so it was not installed.");
            }

            complete = true;
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new UpdateException("The installer download took too long.");
        }
        catch (HttpRequestException e)
        {
            throw new UpdateException($"The download from GitHub failed ({e.Message.TrimEnd('.')}).", e);
        }
        catch (IOException e) when (e is not FileNotFoundException)
        {
            throw new UpdateException($"The download failed ({e.Message.TrimEnd('.')}).", e);
        }
        finally
        {
            if (!complete)
            {
                TryDelete(path);
            }
        }
    }

    private static async Task<byte[]> ReadLimitedAsync(HttpContent content, int limit, CancellationToken ct)
    {
        await using var stream = await content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        using var buffer = new MemoryStream();
        var chunk = new byte[8192];
        int read;
        while ((read = await stream.ReadAsync(chunk, ct).ConfigureAwait(false)) > 0)
        {
            if (buffer.Length + read > limit)
            {
                throw new UpdateException("The release description is far too large to be genuine.");
            }

            buffer.Write(chunk, 0, read);
        }

        return buffer.ToArray();
    }

    private static void TryDelete(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
        }
    }
}
