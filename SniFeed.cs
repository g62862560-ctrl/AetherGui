using System.Net;

namespace AetherGui;

// A small list published on GitHub and cached here; the SNI names unless another url and validate are given.
internal sealed class SniFeed
{
    internal const string Url = "https://raw.githubusercontent.com/g62862560-ctrl/AetherGui/main/sni.txt";
    private const int MaxBytes = 64 * 1024, MaxEntries = 500;
    private static readonly TimeSpan SuccessThrottle = TimeSpan.FromHours(6);
    private static readonly string CachePath = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "AetherGui", "sni-cache.txt");
    private static readonly HttpClient Direct = new(new HttpClientHandler { AllowAutoRedirect = false, UseProxy = false });
    private static readonly HttpClient Tunneled = new(new HttpClientHandler
    {
        AllowAutoRedirect = false, Proxy = new WebProxy($"http://127.0.0.1:{Aether.CoreHttpPort}")
    });
    private static readonly System.Text.UTF8Encoding Utf8 = new(false, true);
    private readonly HttpClient? _http;
    private readonly string _cachePath, _url, _label;
    private readonly Func<string, string[]> _validate;
    private readonly Action<string> _log;
    private readonly TimeProvider _clock;
    private readonly TimeSpan _timeout;
    private DateTimeOffset _lastSuccess;
    private int _connectedCheck;
    private readonly SemaphoreSlim _checkLock = new(1, 1);
    private string[]? _names;

    internal SniFeed(Action<string> log, HttpClient? http = null, string? cachePath = null,
        TimeProvider? clock = null, TimeSpan? timeout = null,
        string url = Url, string label = "SNI feed", Func<string, string[]>? validate = null)
    {
        _url = url;
        _label = label;
        _validate = validate ?? Validate;
        _log = log;
        _http = http;
        _cachePath = cachePath ?? CachePath;
        _clock = clock ?? TimeProvider.System;
        _timeout = timeout ?? TimeSpan.FromSeconds(15);
        if (File.Exists(_cachePath))
        {
            try
            {
                if (new FileInfo(_cachePath).Length > MaxBytes) throw new InvalidDataException();
                _names = _validate(Utf8.GetString(File.ReadAllBytes(_cachePath)));
                _lastSuccess = File.GetLastWriteTimeUtc(_cachePath);
            }
            catch { _log($"{_label}: cached list invalid; using the bundled one."); }
        }
    }

    internal IReadOnlyList<string> Names => _names ?? CoreOptions.MasqueSniSuggestions;
    internal IReadOnlyList<string>? PublishedNames => _names;
    internal bool Pending => NextCheck == TimeSpan.Zero;
    internal TimeSpan NextCheck
    {
        get
        {
            var age = _clock.GetUtcNow() - _lastSuccess;
            return age < TimeSpan.Zero || age >= SuccessThrottle ? TimeSpan.Zero : SuccessThrottle - age;
        }
    }

    internal async Task CheckAsync(bool connected = false, CancellationToken token = default)
    {
        // A tunnel coming up during a direct check must get its chance if the direct request fails.
        if (connected)
        {
            if (Interlocked.Exchange(ref _connectedCheck, 1) != 0) return;
            await _checkLock.WaitAsync();
        }
        else if (!_checkLock.Wait(0)) return;
        string? temp = null;
        try
        {
            if (token.IsCancellationRequested || NextCheck > TimeSpan.Zero) return;
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
            timeout.CancelAfter(_timeout);
            var ct = timeout.Token;
            var http = _http ?? (connected ? Tunneled : Direct);
            using var response = await http.GetAsync(_url, HttpCompletionOption.ResponseHeadersRead, ct);
            if (response.StatusCode != HttpStatusCode.OK) throw new HttpRequestException("Unexpected feed response");
            if (response.Content.Headers.ContentLength is > MaxBytes) throw new InvalidDataException("feed too large");
            await using var stream = await response.Content.ReadAsStreamAsync(ct);
            using var data = new MemoryStream();
            var buffer = new byte[4096];
            int read;
            while ((read = await stream.ReadAsync(buffer, ct)) != 0)
            {
                if (data.Length + read > MaxBytes) throw new InvalidDataException("feed too large");
                data.Write(buffer, 0, read);
            }
            var bytes = data.ToArray();
            var names = _validate(Utf8.GetString(bytes));
            Directory.CreateDirectory(Path.GetDirectoryName(_cachePath)!);
            temp = $"{_cachePath}.{Guid.NewGuid():N}.tmp";
            await File.WriteAllBytesAsync(temp, bytes, ct);
            File.SetLastWriteTimeUtc(temp, _clock.GetUtcNow().UtcDateTime);
            File.Move(temp, _cachePath, true);
            temp = null;
            _names = names;
            _lastSuccess = _clock.GetUtcNow();
            _log($"{_label} updated.");
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException or IOException or InvalidDataException or UnauthorizedAccessException or FormatException or System.Text.DecoderFallbackException)
        {
            _log($"{_label} unavailable; keeping {(_names is null ? "bundled" : "cached")} list.");
        }
        finally
        {
            if (temp is not null)
            {
                try { File.Delete(temp); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            }
            _checkLock.Release();
            if (connected) Volatile.Write(ref _connectedCheck, 0);
        }
    }

    internal static string[] Validate(string text)
    {
        if (System.Text.Encoding.UTF8.GetByteCount(text) > MaxBytes) throw new InvalidDataException("feed too large");
        var names = new List<string>();
        foreach (var line in text.Split('\n'))
        {
            var name = line.TrimEnd('\r');
            if (name.Length == 0) continue;
            if (name != name.Trim() || name.Length > 253 || name.Any(c => c > 127) ||
                CoreOptions.NormalizeMasqueSni(name) != name.ToLowerInvariant() || name.Contains(','))
                throw new FormatException("invalid domain list");
            name = name.ToLowerInvariant();
            if (!names.Contains(name)) names.Add(name);
            if (names.Count > MaxEntries) throw new InvalidDataException("too many domains");
        }
        return [.. names];
    }
}
