using System.Diagnostics;
using System.Net.Http;
using AetherGui;

static class Checks
{
    static void Check(bool condition, string name)
    {
        if (!condition) throw new Exception(name);
        Console.WriteLine("PASS: " + name);
    }

    sealed class TrackedContent : StringContent
    {
        public bool Disposed;
        public TrackedContent() : base("") { }
        protected override void Dispose(bool disposing)
        {
            Disposed = true;
            base.Dispose(disposing);
        }
    }

    sealed class CancelingProbeHandler(CancellationTokenSource cancellation) : HttpMessageHandler
    {
        public TrackedContent Content = new();
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            cancellation.Cancel();
            return Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.OK) { Content = Content });
        }
    }

    sealed class StaticHandler(string body, bool fail = false) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token) =>
            Task.FromResult(fail ? new HttpResponseMessage(System.Net.HttpStatusCode.ServiceUnavailable) :
                new HttpResponseMessage(System.Net.HttpStatusCode.OK) { Content = new StringContent(body) });
    }

    sealed class FeedHandler(Func<int, Task<HttpResponseMessage>> send) : HttpMessageHandler
    {
        public int Count;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token) =>
            send(Interlocked.Increment(ref Count));
    }

    [STAThread]
    static void Main()
    {
        TunRouteChecks.Run();

        var attempts = new List<int>();
        var connection = new ConnectionService();
        connection.RunAsync(0, async (preset, ct) =>
        {
            attempts.Add(Array.IndexOf(Aether.Presets, preset));
            if (attempts.Count == 1) connection.Next();
            else connection.Disconnect();
            await Task.Delay(Timeout.Infinite, ct);
        }, _ => Task.FromResult(true), () => [], _ => { })
            .WaitAsync(TimeSpan.FromSeconds(5)).GetAwaiter().GetResult();
        Check(attempts.SequenceEqual(new[] { 0, Aether.NextPresetIndex(0) }) && !connection.IsRunning,
            "Connection loop advances on Next and terminates on Disconnect");

        attempts.Clear();
        var savedOrder = new[] { 2, 0, 1 };
        connection.RunAsync(-1, (preset, ct) =>
        {
            attempts.Add(Array.IndexOf(Aether.Presets, preset));
            if (attempts.Count == 4) connection.Disconnect();
            else connection.Next();
            return Task.Delay(Timeout.Infinite, ct);
        }, _ => Task.FromResult(true), () => savedOrder.Select(i => Aether.Presets[i]), _ => { })
            .WaitAsync(TimeSpan.FromSeconds(5)).GetAwaiter().GetResult();
        Check(attempts.SequenceEqual(new[] { 2, 0, 1, 2 }) && !connection.IsRunning,
            "Auto follows saved order and tries the entire list before restarting");

        attempts.Clear();
        connection.RunAsync(-1, (p, _) =>
        {
            attempts.Add(Array.IndexOf(Aether.Presets, p));
            connection.Disconnect();
            return Task.CompletedTask;
        }, _ => Task.FromResult(true), () => savedOrder.Select(i => Aether.Presets[i]), _ => { },
            first: new([_ => { attempts.Add(0); return Task.CompletedTask; }, _ => { attempts.Add(1); return Task.CompletedTask; }]))
            .WaitAsync(TimeSpan.FromSeconds(5)).GetAwaiter().GetResult();
        Check(attempts.SequenceEqual([0, 1, 2]), "Each first step runs once, in order, before the head of Auto");

        attempts.Clear();
        var steps = new Queue<Func<CancellationToken, Task>>();
        steps.Enqueue(async token => { attempts.Add(0); connection.Next(); await Task.Delay(5000, token); });
        steps.Enqueue(_ => { attempts.Add(1); steps.Clear(); return Task.CompletedTask; });
        steps.Enqueue(_ => { attempts.Add(9); return Task.CompletedTask; });
        connection.RunAsync(-1, (_, _) => { attempts.Add(2); connection.Disconnect(); return Task.CompletedTask; },
            _ => Task.FromResult(true), () => [Aether.Presets[0]], _ => { }, steps)
            .WaitAsync(TimeSpan.FromSeconds(5)).GetAwaiter().GetResult();
        Check(attempts.SequenceEqual([0, 1, 2]), "Next moves to the next first step, and a connected step drops the rest");

        attempts.Clear();
        var changes = 0;
        connection.RunAsync(-1, (_, _) => { attempts.Add(2); if (attempts.Count > 3) connection.Disconnect(); return Task.CompletedTask; },
            _ => Task.FromResult(true), () => [Aether.Presets[0]], _ => { }, steps, (_, _) =>
            {
                // The network changes before the first and the third try.
                if (changes++ is 0 or 2) steps.Enqueue(_ => { attempts.Add(1); return Task.CompletedTask; });
                return Task.CompletedTask;
            }).WaitAsync(TimeSpan.FromSeconds(8)).GetAwaiter().GetResult();
        Check(attempts.SequenceEqual([1, 2, 1, 2]), "A network change puts that network's own route ahead of the rotation");
        {
            Preset Named(string name) => Aether.Presets.Single(p => p.Name == name);
            Preset h2Psiphon = Named("MASQUE HTTP/2 → Psiphon"), mimPsiphon = Named("MASQUE-in-MASQUE → Psiphon"), h2 = Named("MASQUE HTTP/2");
            Check(Aether.PsiphonFirst(h2, [h2, mimPsiphon, h2Psiphon]).SequenceEqual([h2Psiphon, mimPsiphon])
                && Aether.PsiphonFirst(h2, [h2, mimPsiphon]).SequenceEqual([mimPsiphon])
                && Aether.PsiphonFirst(mimPsiphon, [h2, mimPsiphon, h2Psiphon]).Length == 0,
                "A saved route without Psiphon lets the enabled Psiphon routes go first; a Psiphon route resumes at once");
        }

        CancellationToken sessionToken = default;
        connection.RunAsync(0, (_, _) => throw new InvalidOperationException("Preparation failed"),
            ct => { sessionToken = ct; return Task.FromResult(false); }, () => [], _ => { })
            .GetAwaiter().GetResult();
        Check(sessionToken.IsCancellationRequested && !connection.IsRunning,
            "Failed preparation skips the core and ends the session");
        SecurityChecks.Run();
        Check(TunMode.PowerShell("Write-Output \"Ethernet adapter\"").Trim() == "Ethernet adapter",
            "TUN PowerShell preserves embedded double quotes");
        var alias = "Ethernet O'Brien $adapter";
        Check(TunMode.PowerShell("Write-Output " + TunMode.PsLiteral(alias)).Trim() == alias,
            "TUN interface names remain literal");
        bool queryFailed = false;
        try { TunMode.PowerShell("throw 'test failure'"); }
        catch (InvalidOperationException) { queryFailed = true; }
        Check(queryFailed, "TUN PowerShell failures are not treated as empty route lists");
        Check(!string.IsNullOrWhiteSpace(TunMode.PowerShell(
            "Get-NetRoute -AddressFamily IPv4 -PolicyStore ActiveStore -ErrorAction Stop | Select-Object -ExpandProperty DestinationPrefix")),
            "TUN route query reads the live Windows route table");
        using (var current = Process.GetCurrentProcess())
        {
            Check(ProcessOwnership.MatchesExecutable(current, current.MainModule!.FileName), "Watchdog accepts an exact executable path");
            Check(!ProcessOwnership.MatchesExecutable(current, Path.Combine(Path.GetTempPath(), "aether.exe")),
                "Watchdog rejects an unrelated executable path");
        }

        using (var invalidProcess = new Process())
        {
            var diagnostics = new List<string>();
            Check(!Aether.StopProcess(invalidProcess, diagnostics.Add), "Unconfirmed process exit blocks replacement");
            Check(diagnostics.Any(s => s.Contains("replacement blocked")), "Cleanup failure is diagnosed");
        }
        using (var child = Process.Start(new ProcessStartInfo("cmd.exe", "/c ping -n 30 127.0.0.1 > nul")
        { UseShellExecute = false, CreateNoWindow = true })!)
        {
            Check(Aether.StopProcess(child, _ => { }) && child.HasExited, "Core stop confirms exit before replacement");
            Check(Aether.StopProcess(child, _ => { }), "Already exited core cleanup is idempotent");
        }
        using (var cancel = new CancellationTokenSource())
        using (var handler = new CancelingProbeHandler(cancel))
        using (var client = new HttpClient(handler))
        {
            bool canceled = false;
            try { Aether.PingAsync(client, "http://localhost/probe", cancel.Token).GetAwaiter().GetResult(); }
            catch (OperationCanceledException) { canceled = true; }
            Check(canceled, "Cancellation wins over a late successful probe response");
            Check(handler.Content.Disposed, "Canceled probe response content is disposed");
        }

        var options = CoreOptions.Parse("[\"--tor-bridge\",\"obfs4 1.2.3.4:443 cert=abc iat-mode=0\"]",
            "{\"AETHER_SCAN\":\"balanced\"}", 600);
        Check(options.Arguments.Length == 2 && options.Arguments[1].Contains(" iat-mode=0"), "Arguments preserve spaces");
        Check(options.StartupSeconds == 600, "Advanced timeout");
        var countryOptions = CoreOptions.Parse(options.ArgumentsJson, options.EnvironmentJson, 600, " de ");
        Check(countryOptions.PsiphonRegion == "DE" && countryOptions.IsConfigured, "Country normalized and configured");
        Check(Psiphon.Countries.Select(c => c.Code).Distinct().Count() == Psiphon.Countries.Length
            && Psiphon.Countries.Single(c => c.Code == "DE").Label == "Germany (DE)", "Unique country codes and clean labels");
        Check(SniFeed.Validate("a.example\r\n\r\nb.example\n").SequenceEqual(["a.example", "b.example"])
            && SniFeed.Validate("").Length == 0, "SNI feed accepts domains and an intentional empty list");
        var cachePath = Path.Combine(Path.GetTempPath(), "aether-sni-" + Guid.NewGuid() + ".txt");
        try
        {
            File.WriteAllText(cachePath, "cached.example\n");
            using var failedHttp = new HttpClient(new StaticHandler("", fail: true));
            File.SetLastWriteTimeUtc(cachePath, DateTime.UtcNow.AddHours(-7));
            var delayed = new FeedHandler(async _ => { await Task.Delay(150); return new HttpResponseMessage(System.Net.HttpStatusCode.OK) { Content = new StringContent("new.example\n") }; });
            using (var concurrentHttp = new HttpClient(delayed))
            {
                var concurrent = new SniFeed(_ => { }, concurrentHttp, cachePath);
                var one = concurrent.CheckAsync();
                var two = concurrent.CheckAsync();
                Task.WhenAll(one, two).GetAwaiter().GetResult();
                Check(delayed.Count == 1 && concurrent.Names.SequenceEqual(["new.example"]), "Concurrent feed checks coalesce under throttle");
            }
            var redirectHandler = new FeedHandler(_ => Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.Redirect)));
            using (var redirectHttp = new HttpClient(redirectHandler))
            {
                File.SetLastWriteTimeUtc(cachePath, DateTime.UtcNow.AddHours(-7));
                var redirected = new SniFeed(_ => { }, redirectHttp, cachePath);
                redirected.CheckAsync().GetAwaiter().GetResult();
                Check(redirectHandler.Count == 1 && redirected.Names.SequenceEqual(["new.example"]) && redirected.Pending,
                    "Feed rejects redirects and retains last-good data");
            }
            var releaseDirect = new TaskCompletionSource<HttpResponseMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
            var retryHandler = new FeedHandler(n => n == 1 ? releaseDirect.Task : Task.FromResult(
                new HttpResponseMessage(System.Net.HttpStatusCode.OK) { Content = new StringContent("retry.example\n") }));
            using (var retryHttp = new HttpClient(retryHandler))
            {
                var retryFeed = new SniFeed(_ => { }, retryHttp, cachePath);
                var direct = retryFeed.CheckAsync();
                var connected = retryFeed.CheckAsync(connected: true);
                Check(retryHandler.Count == 1 && !connected.IsCompleted, "Connected retry waits for the in-flight direct check");
                releaseDirect.SetResult(new HttpResponseMessage(System.Net.HttpStatusCode.ServiceUnavailable));
                Task.WhenAll(direct, connected).GetAwaiter().GetResult();
                Check(retryHandler.Count == 2 && retryFeed.Names.SequenceEqual(["retry.example"]), "Connected retry replaces failed direct feed");
                new SniFeed(_ => { }, retryHttp, cachePath).CheckAsync().GetAwaiter().GetResult();
                Check(retryHandler.Count == 2, "Fresh cache throttles requests across restart");
            }
            File.WriteAllText(cachePath, "cached.example\n");
            var feed = new SniFeed(_ => { }, failedHttp, cachePath);
            Check(feed.Names.SequenceEqual(["cached.example"]), "SNI feed loads validated cached list");
            File.SetLastWriteTimeUtc(cachePath, DateTime.UtcNow.AddHours(-7));
            feed = new SniFeed(_ => { }, failedHttp, cachePath);
            feed.CheckAsync().GetAwaiter().GetResult();
            Check(feed.Names.SequenceEqual(["cached.example"]) && feed.Pending, "SNI feed keeps cached list after fetch failure");
            File.WriteAllText(cachePath, "bad_domain.example\n");
            var invalidCache = new SniFeed(_ => { }, failedHttp, cachePath);
            Check(invalidCache.Names.SequenceEqual(CoreOptions.MasqueSniSuggestions), "Invalid cache falls back to bundled suggestions");
            using var emptyHttp = new HttpClient(new StaticHandler(""));
            var cleared = new SniFeed(_ => { }, emptyHttp, cachePath);
            cleared.CheckAsync().GetAwaiter().GetResult();
            Check(cleared.Names.Count == 0 && !cleared.Pending, "A successful empty feed intentionally clears suggestions");
            var p = Aether.Presets.First(Aether.UsesMasque);
            Check(Aether.SniAttempts(p, new(), "removed.example", new(), cleared.PublishedNames).SequenceEqual([null]),
                "An empty feed removes old last-good and does not restore bundled suggestions");
            Check(Aether.SniAttempts(p, new CoreOptions { MasqueSni = "personal.example" }, "personal.example", new(), cleared.PublishedNames)[0] == "personal.example",
                "Explicit personal SNI remains available after removal from feed");
            Check(Aether.SniAttempts(p, new(), "removed.example", new() { "fresh.example" }, ["fresh.example"])[0] == "fresh.example",
                "Exhausted rotation restarts with current feed, not bundled names");
            Check(new SniFeed(_ => { }, failedHttp, cachePath).Names.Count == 0, "Empty cache survives restart");
        }
        finally { File.Delete(cachePath); File.Delete(cachePath + ".tmp"); }
        foreach (var invalidFeed in new[] { "https://bad.example", "bad_name.example", "bad.example extra", " bad.example", "a.example, b.example" })
        {
            bool rejected = false;
            try { SniFeed.Validate(invalidFeed); } catch (FormatException) { rejected = true; }
            Check(rejected, "SNI feed rejects invalid input: " + invalidFeed);
        }
        Check(CoreOptions.NormalizeMasqueSni("a.example،b.example؛a.example") == "a.example,b.example", "Persian punctuation separates pasted SNI domains");
        Check(CoreOptions.NormalizeMasqueSni(" ChatGPT.com, https://www.chatgpt.com/path ;chatgpt.com. ") == "chatgpt.com,www.chatgpt.com"
            && CoreOptions.NormalizeMasqueSni(null) == "" && CoreOptions.NormalizeMasqueSni(" , ") == "",
            "MASQUE SNI normalized, deduplicated and optional");
        foreach (var invalid in new[] { "localhost", "-bad.com", "bad-.com", "bad_name.com", "https://", "a..com", "1.2" })
        {
            bool rejected = false;
            try { CoreOptions.NormalizeMasqueSni(invalid); } catch (FormatException) { rejected = true; }
            Check(rejected, "Reject invalid MASQUE SNI " + invalid);
        }
        var sniOptions = CoreOptions.Parse("[\"--stats\"]", "{\"AETHER_MASQUE_SNI\":\"\"}", 450, "DE", " ChatGPT.com ");
        Check(sniOptions.MasqueSni == "chatgpt.com" && sniOptions.PsiphonRegion == "DE" && sniOptions.IsConfigured
            && sniOptions.AutoMasqueSni, "MASQUE SNI normalized and configured with auto rotation on by default");
        foreach (var invalid in new[] { "ZZ", "DE,US", "--help", "D", "🇩🇪" })
        {
            bool rejected = false;
            try { CoreOptions.Parse("[]", "{}", 300, invalid); } catch (FormatException) { rejected = true; }
            Check(rejected, "Reject invalid country " + invalid);
        }
        var countryPath = Path.Combine(Path.GetTempPath(), "aether-country-" + Guid.NewGuid() + ".json");
        try
        {
            sniOptions.Save(countryPath);
            var loaded = CoreOptions.Load(countryPath);
            Check(loaded.MasqueSni == "chatgpt.com" && loaded.PsiphonRegion == "DE" && loaded.Arguments.SequenceEqual(sniOptions.Arguments)
                && loaded.EnvironmentVariables["AETHER_MASQUE_SNI"] == "" && loaded.StartupSeconds == 450 && loaded.AutoMasqueSni,
                "MASQUE SNI persistence preserves expert settings");
            CoreOptions.Parse("[]", "{}", 300, null, "chatgpt.com", false).Save(countryPath);
            Check(!CoreOptions.Load(countryPath).AutoMasqueSni && CoreOptions.Load(countryPath).MasqueSni == "chatgpt.com",
                "Auto random SNI can be turned off and saved");
            File.WriteAllText(countryPath, "{\"Arguments\":[],\"EnvironmentVariables\":{},\"StartupSeconds\":300}");
            Check(CoreOptions.Load(countryPath).MasqueSni == "" && CoreOptions.Load(countryPath).PsiphonRegion == ""
                && CoreOptions.Load(countryPath).AutoMasqueSni, "Legacy settings default to Automatic, empty SNI and auto rotation");
            countryOptions.Save(countryPath);
            loaded = CoreOptions.Load(countryPath);
            Check(loaded.PsiphonRegion == "DE" && loaded.Arguments.SequenceEqual(options.Arguments)
                && loaded.EnvironmentVariables["AETHER_SCAN"] == "balanced" && loaded.StartupSeconds == 600, "Country persistence preserves expert settings");
            new CoreOptions().Save(countryPath);
            Check(CoreOptions.Load(countryPath).PsiphonRegion == "" && CoreOptions.Load(countryPath).MasqueSni == "", "Automatic persistence");
        }
        finally { File.Delete(countryPath); File.Delete(countryPath + ".tmp"); }
        Check(Aether.ParseExit("[+] masque-in-masque exit: 104.28.214.161, IR via FRA, 448ms to cloudflare, warp on")
            is { Ip: "104.28.214.161", CountryCode: "IR", Colo: "FRA", LatencyMs: 448, Warp: true }, "Exit line parsed with colo and warp");
        Check(Aether.ParseExit("[+] psiphon exit: 1.2.3.4, US, 250ms to cloudflare, warp off")
            is { CountryCode: "US", Colo: null, LatencyMs: 250, Warp: false }, "Psiphon exit parsed without colo or warp");
        Check(Aether.ParseExit("Listening on 127.0.0.1:1818") is null, "Non-exit lines are ignored");
        Check(Aether.CountryName("US") == "United States" && Aether.CountryName("DE") == "Germany"
            && Aether.CountryName("ZZ") == "ZZ", "Exit country names resolve, unknown codes pass through");
        Check(Aether.CountryFlag("ZZ") is null, "Unknown exit country has no flag image");
        _ = Aether.CountryFlag("DE"); // must not throw; the image is embedded in the app, not the test host
        foreach (var preset in Aether.Presets)
        {
            var args = Aether.CreateStartInfo(preset, countryOptions).ArgumentList.ToList();
            bool usesPsiphon = preset.Args.Split(' ').Any(a => a is "--psiphon" or "--psiphon-only" or "--psiphon-reverse");
            Check(args.Contains("--psiphon-region") == usesPsiphon, preset.Name + " country scope");
            if (usesPsiphon) Check(args[args.IndexOf("--psiphon-region") + 1] == "DE", preset.Name + " country value");
            Check(!Aether.CreateStartInfo(preset, new()).ArgumentList.Contains("--psiphon-region"), preset.Name + " Automatic adds no flag");
        }
        foreach (var json in new[] { "[\"--psiphon-region\",\"US\"]", "[\"--psiphon-region=US\"]" })
        {
            var expert = CoreOptions.Parse(json, "{}", 300, "DE");
            var args = Aether.CreateStartInfo(new Preset("test", "--psiphon-only"), expert).ArgumentList;
            Check(expert.HasPsiphonRegionOverride && !args.Contains("DE") && expert.Arguments.All(args.Contains), "Expert region flag preserved without conflict");
        }
        var envRegion = CoreOptions.Parse("[]", "{\"AETHER_PSIPHON_REGION\":\"US\"}", 300, "DE");
        var envInfo = Aether.CreateStartInfo(new Preset("test", "--psiphon-only"), envRegion);
        Check(!envInfo.ArgumentList.Contains("--psiphon-region") && envInfo.Environment["AETHER_PSIPHON_REGION"] == "US", "Expert region environment takes precedence");
        var masqueOptions = CoreOptions.Parse("[]", "{}", 300, null, "chatgpt.com");
        foreach (var preset in Aether.Presets)
        {
            var args = Aether.CreateStartInfo(preset, masqueOptions).ArgumentList.ToList();
            bool usesMasque = preset.Args.Split(' ').Any(a => a is "--masque" or "--mim" or "--masque-in-masque" or "--gool");
            Check(args.Contains("--masque-sni") == usesMasque, preset.Name + " MASQUE SNI scope");
            if (usesMasque) Check(args[args.IndexOf("--masque-sni") + 1] == "chatgpt.com", preset.Name + " MASQUE SNI value");
            Check(!Aether.CreateStartInfo(preset, new()).ArgumentList.Contains("--masque-sni"), preset.Name + " automatic adds no SNI flag");
        }
        foreach (var json in new[] { "[\"--masque-sni\",\"github.com\"]", "[\"--masque-sni=github.com\"]" })
        {
            var expert = CoreOptions.Parse(json, "{}", 300, null, "chatgpt.com");
            var args = Aether.CreateStartInfo(new Preset("test", "--masque"), expert).ArgumentList;
            Check(expert.HasMasqueSniOverride && !args.Contains("chatgpt.com") && expert.Arguments.All(args.Contains), "Expert SNI flag preserved without conflict");
        }
        var envSni = CoreOptions.Parse("[]", "{\"AETHER_MASQUE_SNI\":\"github.com\"}", 300, null, "chatgpt.com");
        var envSniInfo = Aether.CreateStartInfo(new Preset("test", "--masque"), envSni);
        Check(!envSniInfo.ArgumentList.Contains("--masque-sni") && envSniInfo.Environment["AETHER_MASQUE_SNI"] == "github.com", "Expert SNI environment takes precedence");
        var manualSni = CoreOptions.Parse("[]", "{}", 300, null, "chatgpt.com");
        var overrideArgs = Aether.CreateStartInfo(new Preset("test", "--masque"), manualSni, masqueSniOverride: "github.com").ArgumentList;
        Check(overrideArgs.Contains("github.com") && !overrideArgs.Contains("chatgpt.com"), "Auto-selected SNI override reaches the core");
        Check(!Aether.CreateStartInfo(new Preset("test", "--masque"), manualSni, masqueSniOverride: "").ArgumentList.Contains("--masque-sni"),
            "Empty SNI override lets the core decide");
        var candidates = Aether.SniCandidates("chatgpt.com", "github.com, chess.com", ["chess.com"], new Random(7));
        Check(candidates.Take(2).SequenceEqual(["chatgpt.com", "github.com"])
            && !candidates.Contains("chess.com") && candidates.Distinct().Count() == candidates.Count
            && candidates.Count == CoreOptions.MasqueSniSuggestions.Length - 1
            && CoreOptions.MasqueSniSuggestions.Where(n => n != "chess.com").All(candidates.Contains),
            "Auto SNI candidates: last good, custom names, shuffled suggestions");
        foreach (var preset in Aether.Presets)
        {
            var names = Aether.SniAttempts(preset, masqueOptions, "last.example");
            if (Aether.UsesMasque(preset))
            {
                Check(names.Count == 2 && names.All(n => n?.Split(',').Length == 5)
                    && names.SelectMany(n => n!.Split(',')).Distinct().Count() == 10,
                    preset.Name + " gets two Auto scans of five different names each");
                foreach (var batch in names)
                {
                    var args = Aether.CreateStartInfo(preset, masqueOptions, masqueSniOverride: batch).ArgumentList;
                    Check(args.Count(a => a == "--masque-sni") == 1 && args[args.IndexOf("--masque-sni") + 1] == batch,
                        "The whole SNI batch reaches one core run");
                }
            }
            else Check(names.SequenceEqual([null]), preset.Name + " no rotation");
            Check(Aether.SniAttempts(preset, envSni, "last.example").SequenceEqual([null])
                && Aether.SniAttempts(preset, new CoreOptions { AutoMasqueSni = false, MasqueSni = "chatgpt.com" }, "last.example").SequenceEqual([null]),
                preset.Name + " manual and expert settings disable SNI rotation");
        }
        var rotationPreset = Aether.Presets.First(Aether.UsesMasque);
        var wg = Aether.Presets.Single(p => p.Name == "WireGuard");
        Check(Aether.ResumePreset(rotationPreset.Name, "ok.example", [wg, rotationPreset], new(), ["ok.example"]) == rotationPreset
            && Aether.ResumePreset(wg.Name, "", [wg], new(), []) == wg && Aether.ResumeSeconds == 30,
            "Resume a working enabled route, including routes without SNI, for 30 seconds");
        Check(Aether.ResumePreset(rotationPreset.Name, "ok.example", [wg], new(), ["ok.example"]) is null
            && Aether.ResumePreset(rotationPreset.Name, "ok.example", [rotationPreset], new(), []) is null
            && Aether.ResumePreset(rotationPreset.Name, "ok.example", [rotationPreset], envSni, ["ok.example"]) is null,
            "Never resume removed routes, removed names or names superseded by expert settings");
        var routes = RouteMemory.Parse(RouteMemory.Format([new("", rotationPreset.Name, "old.example", "old.example")]));
        Check(RouteMemory.Find(routes, "A").Sni == "old.example", "The route saved by an older version is used until a network has its own");
        routes = RouteMemory.Connected(routes, "A", rotationPreset.Name, "a.example");
        routes = RouteMemory.Connected(routes, "B", wg.Name, "");
        Check(RouteMemory.Find(routes, "A") is { Sni: "a.example", Names: "a.example,old.example" }
            && RouteMemory.Find(routes, "B") is { Sni: "", Names: "" } && RouteMemory.Find(routes, "C").Protocol is null,
            "Each network keeps its own route and server names");
        routes = RouteMemory.Failed(routes, "A");
        Check(routes[0].Network == "B" && RouteMemory.Find(routes, "A") is { Protocol: null, Sni: "", Names: "a.example,old.example" }
            && RouteMemory.Find(routes, "B").Protocol == wg.Name, "A failed route is dropped for its network only and its names stay");
        foreach (var name in new[] { "b.example", "c.example", "b.example" }) routes = RouteMemory.Connected(routes, "A", wg.Name, name);
        Check(RouteMemory.Find(routes, "A").Names == "b.example,c.example,a.example", "The newest three working names are kept");
        for (var i = 0; i < 30; i++) routes = RouteMemory.Connected(routes, $"N{i}", wg.Name, "");
        Check(routes.Count == 20 && routes[0].Network == "N29", "The oldest networks are forgotten");
        Check(RouteMemory.Parse("broken").Count == 0 && RouteMemory.Parse("[null,{\"Network\":\"x\",\"Sni\":\"bad_name\"}]").Count == 0,
            "A damaged route list is ignored");
        var twenty = Enumerable.Range(0, 20).Select(i => $"n{i}.example").ToArray();
        var known = Aether.SniAttempts(rotationPreset, new(), "n7.example,gone.example,n3.example", new(), twenty);
        Check(known[0]!.StartsWith("n7.example,n3.example,") && known[0]!.Split(',').Length == 5 && !known[1]!.Contains("n7.example"),
            "Names that worked on this network lead the first batch, removed names do not, and the second batch is new");
        Check(Aether.SniAttempts(rotationPreset, new(), "n7.example,n3.example", new(), twenty, auto: false)[0]!.StartsWith("n7.example,n3.example,"),
            "A manual protocol also starts with the names that worked");
        {
            Preset Named(string name) => Aether.Presets.Single(p => p.Name == name);
            Preset h2Psiphon = Named("MASQUE HTTP/2 → Psiphon"), mimPsiphon = Named("MASQUE-in-MASQUE → Psiphon"), h2 = Named("MASQUE HTTP/2");
            Preset[] all = [h2Psiphon, mimPsiphon, h2];
            var operators = Operators.Parse(Operators.Bundled);
            Check(operators.All(o => o.Codes.All(c => c.StartsWith("432")) && o.Routes.All(r => Aether.Presets.Any(p => p.Name == r)))
                && operators.All(o => o.Sni.All(File.ReadAllLines("sni.txt").Contains)), "The bundled provider list names real protocols and published SNIs");
            var mci = operators.Single(o => o.Id == "mci");
            Check(Operators.Plan(null, all, mci).SequenceEqual([mimPsiphon]) && Operators.Plan(null, all, null).Length == 0
                && Operators.Plan(null, [h2Psiphon], mci).Length == 0, "A new network starts with its provider's enabled routes");
            Check(Operators.Plan(h2, all, mci).SequenceEqual([mimPsiphon, h2Psiphon, h2])
                && Operators.Plan(h2Psiphon, all, mci).SequenceEqual([h2Psiphon, mimPsiphon])
                && Operators.Plan(mimPsiphon, all, mci).SequenceEqual([mimPsiphon]),
                "The saved route keeps its place, the provider's routes order or follow it, none twice");
            Check(Operators.Names("own.example", mci with { Sni = ["a.example", "b.example", "c.example"] }) == "own.example,a.example,b.example",
                "This device's own names come before the provider's");
            foreach (var bad in new[] { "", "null", "{}", "[null]", "[{\"id\":\"x\"}]", "[{\"id\":\"x\",\"name\":\"X\",\"codes\":[],\"routes\":[],\"sni\":[\"bad_name\"]}]" })
            {
                var rejected = false;
                try { Operators.Parse(bad); } catch (FormatException) { rejected = true; }
                Check(rejected, "A broken provider list is rejected: " + bad);
            }
        }
        var manySnis = new CoreOptions { MasqueSni = "one.example,two.example,three.example,four.example,five.example,six.example,seven.example" };
        var triedSnis = new HashSet<string>();
        var pool = Aether.SniCandidates("last.example", manySnis.MasqueSni).ToHashSet();
        var remaining = new HashSet<string> { "one.example", "two.example" };
        var pair = Aether.SniAttempts(rotationPreset, new(), "one.example", remaining, ["one.example", "two.example", "three.example"]);
        Check(pair.Count == 2 && pair[0]!.StartsWith("three.example,") && !pair[1]!.StartsWith("three.example,")
            && pair.All(b => b!.Split(',').Distinct().Count() == 3) && remaining.Count == 0,
            "Short pools use every name once per scan, with an untried name first and a different second lead");
        Check(Aether.SniAttempts(rotationPreset, new(), suggestions: ["only.example"]).SequenceEqual(["only.example", "only.example"]),
            "A single available name still gets two tries");
        Check(Aether.AutoSniSeconds(300) == 30 && Aether.AutoSniSeconds(10) == 10,
            "Auto SNI caps each run at 30s and respects a shorter setting");
        var firstBatch = Aether.SniAttempts(rotationPreset, manySnis, "last.example", triedSnis, auto: false);
        Check(firstBatch.Single() == "last.example,one.example,two.example,three.example,four.example", "Manual protocol passes one batch in priority order");
        while (triedSnis.Count < pool.Count)
        {
            var batch = Aether.SniAttempts(rotationPreset, manySnis, "last.example", triedSnis, auto: false).Single()!.Split(',');
            Check(batch.Length is > 0 and <= 5 && !batch.Any(triedSnis.Contains), "SNI batches do not repeat before exhaustion");
            triedSnis.UnionWith(batch);
        }
        Check(Aether.SniAttempts(rotationPreset, manySnis, "last.example", triedSnis, auto: false).SequenceEqual(firstBatch), "SNI rotation restarts after exhaustion");
        Check(Aether.MasqueTunnelValidated("[h2] tunnel validated (end-to-end data confirmed); exposing socks5")
            && Aether.MasqueTunnelValidated("[+] masque tunnel validated (end-to-end data confirmed); exposing socks5")
            && !Aether.MasqueTunnelValidated("[+] [?8] wireguard tunnel validated (end-to-end data confirmed)")
            && !Aether.MasqueTunnelValidated("[h2] data-plane validation timed out; edge accepts control but drops traffic")
            && !Aether.MasqueTunnelValidated("[h2] connect-ip request sent to edge"),
            "MASQUE readiness requires a validated end-to-end tunnel");
        foreach (var value in new[] { "[\"--bind=0.0.0.0:80\"]", "[\"--tor\"]", "[null]", "[1]", "{}" })
        {
            bool rejected = false;
            try { CoreOptions.Parse(value, "{}", 300); }
            catch (Exception ex) when (ex is FormatException or System.Text.Json.JsonException) { rejected = true; }
            Check(rejected, "Reject invalid arguments " + value);
        }
        foreach (var value in new[] { "{\"AETHER_SOCKS\":\"x\"}", "{\"PATH\":\"x\"}", "{\"AETHER_IP\":null}" })
        {
            bool rejected = false;
            try { CoreOptions.Parse("[]", value, 300); }
            catch (FormatException) { rejected = true; }
            Check(rejected, "Reject invalid environment " + value);
        }
        foreach (var preset in Aether.Presets)
        {
            var info = Aether.CreateStartInfo(preset, options);
            var args = info.ArgumentList.ToList();
            string Value(string flag) => args[args.IndexOf(flag) + 1];
            bool tor = preset.Args.Split(' ').Contains("--tor"), psiphon = preset.Args.Split(' ').Contains("--psiphon");
            string socks = $"127.0.0.1:{Aether.SocksPort}";
            Check(Value("--bind") == (tor || psiphon ? "127.0.0.1:1822" : socks), preset.Name + " base listener");
            Check(Value(preset.HttpFlag) == $"127.0.0.1:{Aether.CoreHttpPort}", preset.Name + " HTTP exit");
            if (tor) Check(Value("--tor-bind") == socks, "Tor SOCKS exit");
            if (psiphon) Check(Value("--psiphon-bind") == socks, "Psiphon SOCKS exit");
            Check(info.Environment["AETHER_SCAN"] == "balanced" && !args.Contains("--turbo"), "Environment overrides defaults");
            Check(args.Contains(options.Arguments[1]) && !info.UseShellExecute, "No shell splitting");
        }
        Check(Aether.CreateStartInfo(Aether.Presets[0], new CoreOptions(), "balanced").Environment["AETHER_SCAN"] == "balanced", "Chosen scan mode reaches the core");
        Check(Aether.CreateStartInfo(Aether.Presets[0], new CoreOptions()).Environment["AETHER_SCAN"] == "turbo", "Fast scan is the default");
        Check(Aether.CreateStartInfo(Aether.Presets[0], new CoreOptions()).Environment["AETHER_QUICK_RECONNECT"] == "1"
            && Aether.CreateStartInfo(Aether.Presets[0], new CoreOptions(), freshScan: true).Environment["AETHER_QUICK_RECONNECT"] == "0",
            "A fresh scan skips the remembered gateways");
        Check(new[] { "aether.toml", "aether-masque.toml", "aether-masque-gool.toml" }.All(n => !Aether.IsCacheEntry(n))
            && new[] { "aether-lastconn.toml", "aether-masque-lastconn.toml", "aether-tor", "aether-psiphon" }.All(Aether.IsCacheEntry)
            && Aether.IsIdentityFile("aether-masque.toml") && !Aether.IsIdentityFile("aether-lastconn.toml"),
            "Clearing the cache never deletes a WARP identity");
        {
            var retried = new List<int>();
            var loop = new ConnectionService();
            loop.RunAsync(-1, (preset, ct) =>
            {
                retried.Add(Array.IndexOf(Aether.Presets, preset));
                if (retried.Count == 1) loop.Retry = preset;
                else loop.Disconnect();
                return Task.CompletedTask;
            }, _ => Task.FromResult(true), () => [Aether.Presets[0], Aether.Presets[1]], _ => { })
                .WaitAsync(TimeSpan.FromSeconds(5)).GetAwaiter().GetResult();
            Check(retried.SequenceEqual(new[] { 0, 0 }), "A network change or new scan retries the same protocol");
        }
        Check(Aether.IsSlowRoute(Aether.Presets.First(p => p.Args.Contains("--psiphon")))
            && !Aether.IsSlowRoute(Aether.Presets[0]), "Psiphon and Tor routes get the patient monitor");
        {
            int Index(string name) => Array.FindIndex(Aether.Presets, p => p.Name == name);
            var preferred = new[] { "MASQUE HTTP/2 → Psiphon", "MASQUE-in-MASQUE → Psiphon", "WireGuard → Psiphon", "WARP-in-WARP → Psiphon", "WireGuard-in-MASQUE (gool)", "WireGuard", "MASQUE HTTP/2", "MASQUE HTTP/2 + fragmentation", "MASQUE-in-MASQUE HTTP/2", "WireGuard-in-MASQUE HTTP/2", "MASQUE", "MASQUE-in-MASQUE", "WARP-in-WARP (gool)" };
            Check(Enumerable.Range(0, 20).All(_ => Aether.AutoOrder(new Dictionary<int, int>()).Select(p => p.Name).Take(preferred.Length).SequenceEqual(preferred)),
                "The fresh default Auto order is the chosen order");
            Check(Aether.AutoOrder(new Dictionary<int, int> { [Index("WireGuard")] = -1 })[0].Name != "WireGuard",
                "Failed WireGuard does not keep default priority");
            var past = new Dictionary<int, int> { [Index("WireGuard")] = 9000, [Index("MASQUE")] = 3000, [Index("MASQUE-in-MASQUE")] = -1 };
            var reordered = Aether.AutoOrder(past, [Index("WireGuard"), Index(preferred[1]), Index("MASQUE"), Index(preferred[0])]);
            Check(reordered.Select(p => p.Name).SequenceEqual([preferred[0], preferred[1], "WireGuard", "MASQUE"]),
                "Both enabled MASQUE Psiphon routes lead Auto even after reranking");
            var order = Aether.AutoOrder(past).Select(p => p.Name).ToList();
            Check(order.Take(preferred.Length).SequenceEqual(preferred)
                && order.Count == Aether.AutoPresets.Length, "Past connect times do not change the fresh default order");
            var manual = Aether.ParseOrder($"{Index("Tor alone")},x,{Index("MASQUE")},{Index("Tor alone")},999,-1");
            Check(Aether.AutoOrder(past, manual).Select(p => p.Name).SequenceEqual(["Tor alone", "MASQUE"]), "Manual Auto order used as is, junk dropped");
            Check(Aether.AutoOrder(past, []).Count == Aether.AutoPresets.Length, "Empty manual order falls back to ranking");
            // User put WireGuard (9000 ms) first; a new 2000 ms MASQUE goes before it, a failed one to the end, the rest stay.
            int m = Index("MASQUE"), w = Index("WireGuard"), t = Index("Tor alone");
            int[] mine = [w, t, m];
            Check(Aether.Rerank(mine, new Dictionary<int, int>(past) { [m] = 2000 }, m).SequenceEqual([m, w, t]), "Faster tested protocol moves up");
            Check(Aether.Rerank(mine, new Dictionary<int, int>(past) { [w] = -1 }, w).SequenceEqual([t, m, w]), "Failed protocol moves to the end");
            Check(Aether.Rerank(mine, past, Index("WireGuard-in-MASQUE (gool)")) == mine, "Untested-in-order protocol changes nothing");
            int once = Aether.NextConnectMs(4200, -1), twice = Aether.NextConnectMs(once, -1);
            Check(!Aether.NeedsFreshScan(0) && !Aether.NeedsFreshScan(once) && Aether.NeedsFreshScan(twice)
                && Aether.ParseConnectMs(Aether.FormatConnectMs(new Dictionary<int, int> { [0] = twice }))[0] == twice
                && Aether.NextConnectMs(twice, 3000) == 3000, "A full scan starts after two failures in a row; a success resets the count");
            var saved = Aether.ParseConnectMs(Aether.FormatConnectMs(past) + ",999:5,x:1,3");
            Check(saved.Count == 3 && saved[Index("MASQUE")] == 3000 && saved[Index("MASQUE-in-MASQUE")] == -1, "Connect times round-trip, junk dropped");
        }
        Check(Aether.ValidPort(10808) is null && Aether.ValidPort(80) is not null
            && new[] { 1818, 1820, 1821, 1822, 1823 }.All(p => Aether.ValidPort(p) is not null), "Custom port validated");
        {
            // Fake core listeners answer with their name; the mixed port must pick by the first byte.
            using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            static System.Net.Sockets.TcpListener Fake(int port, string name, CancellationToken ct)
            {
                var l = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, port); l.Start();
                _ = Task.Run(async () => { using var c = await l.AcceptTcpClientAsync(ct); await c.GetStream().ReadAsync(new byte[1], ct);
                    await c.GetStream().WriteAsync(System.Text.Encoding.ASCII.GetBytes(name), ct); await Task.Delay(500, ct); }, ct);
                return l;
            }
            static string Ask(int port, byte first)
            {
                using var c = new System.Net.Sockets.TcpClient("127.0.0.1", port);
                c.GetStream().Write([first]);
                var buf = new byte[5];
                return System.Text.Encoding.ASCII.GetString(buf, 0, c.GetStream().Read(buf));
            }
            var socks = Fake(Aether.SocksPort, "socks", stop.Token); var http = Fake(Aether.CoreHttpPort, "http", stop.Token);
            var proxy = MixedProxy.Start(18190, stop.Token);
            Check(Ask(18190, 5) == "socks" && Ask(18190, (byte)'C') == "http", "Mixed port routes SOCKS5 and HTTP");
            stop.Cancel(); socks.Stop(); http.Stop();
            proxy.WaitAsync(TimeSpan.FromSeconds(5)).GetAwaiter().GetResult();
            using var restart = new CancellationTokenSource();
            var restarted = MixedProxy.Start(18190, restart.Token);
            restart.Cancel();
            restarted.WaitAsync(TimeSpan.FromSeconds(5)).GetAwaiter().GetResult();
            Check(restarted.IsCompletedSuccessfully, "Mixed proxy can rebind after disconnect");
        }
        {
            var listener = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, Aether.SocksPort);
            listener.Start();
            try
            {
                Check(Aether.BusyCorePort(new Preset("test", "--masque")) == Aether.SocksPort,
                    "Occupied core port is detected before starting the rotation");
                using var proc = System.Diagnostics.Process.GetCurrentProcess();
                using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(2));
                var result = Aether.WaitConnectedAsync(proc, 1, stop.Token, realDelayTest: false).GetAwaiter().GetResult();
                Check(result.Connected && result.DelayMs is null, "Disabled real delay test only requires the local proxy");
                using var validationStop = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                var stages = new List<ConnectionStage>();
                var unvalidated = Aether.WaitConnectedAsync(proc, 30, validationStop.Token, realDelayTest: false,
                    isReady: () => true, validationTimeoutMs: 100, validated: () => false, progress: stages.Add).GetAwaiter().GetResult();
                Check(stages.SequenceEqual([ConnectionStage.Proxy]), "Open port alone does not claim internet testing or success");
                Check(!unvalidated.Connected && !validationStop.IsCancellationRequested,
                    "An open proxy and ready marker cannot bypass MASQUE validation");
                var validated = Aether.WaitConnectedAsync(proc, 30, validationStop.Token, realDelayTest: false,
                    isReady: () => true, validationTimeoutMs: 100, validated: () => true).GetAwaiter().GetResult();
                Check(validated.Connected, "A validated tunnel with an open, ready proxy connects");
                var noInternet = Aether.WaitConnectedAsync(proc, 30, validationStop.Token, realDelayTest: false,
                    isReady: () => true, validationTimeoutMs: 100, validated: () => true,
                    firstPingFailed: _ => Task.FromResult(true)).GetAwaiter().GetResult();
                Check(!noInternet.Connected, "MASQUE first connectivity probe failure rejects the SNI");
                stages.Clear();
                var goodInternet = Aether.WaitConnectedAsync(proc, 30, validationStop.Token, realDelayTest: false,
                    isReady: () => true, validationTimeoutMs: 100, validated: () => true,
                    firstPingFailed: _ => Task.FromResult(false), progress: stages.Add).GetAwaiter().GetResult();
                Check(stages.SequenceEqual([ConnectionStage.Proxy, ConnectionStage.Internet]), "Proxy and actual internet test report separate stages");
                Check(goodInternet.Connected, "A passing initial connectivity probe accepts the SNI");
                using var session = new CancellationTokenSource(TimeSpan.FromSeconds(4));
                var late = Aether.WaitConnectedAsync(proc, 1, session.Token, validated: () => true, validationTimeoutMs: 1000,
                    firstPingFailed: async token => { await Task.Delay(2500, token); return false; }, autoSni: true).GetAwaiter().GetResult();
                Check(!late.Connected && !session.IsCancellationRequested, "An Auto SNI deadline stops even a running probe, not the session");
            }
            finally { listener.Stop(); }
        }
        {
            var unsigned = Path.GetTempFileName();
            Check(!Psiphon.IsSignedByPsiphon(unsigned), "Unsigned psiphon3.exe rejected");
            File.Delete(unsigned);
            var real = Path.Combine(AppContext.BaseDirectory, @"..\..\..\..\publish\psiphon3.exe");
            if (File.Exists(real)) Check(Psiphon.IsSignedByPsiphon(real), "Real psiphon3.exe signature accepted");
            var tampered = Path.GetTempFileName();
            if (File.Exists(real)) { var b = File.ReadAllBytes(real); b[b.Length / 2] ^= 1; File.WriteAllBytes(tampered, b); }
            if (File.Exists(real)) Check(!Psiphon.IsSignedByPsiphon(tampered), "Tampered psiphon3.exe rejected");
            File.Delete(tampered);
        }
        Check(Aether.ParseVersion("v2.4.0") == new Version(2, 4, 0) && Aether.ParseVersion("aether 2.3.0\n") == new Version(2, 3, 0), "Release tag and core output parse");
        Check(Aether.ParseVersion("1.0.0.0") == Aether.ParseVersion("v1.0.0") && Aether.ParseVersion("nightly") is null, "Version compare ignores the fourth part");
        Check(new Aether.Updates(new Version(2, 3, 0), new Version(2, 4, 0), null, null).CoreNewer
            && !new Aether.Updates(new Version(2, 4, 0), new Version(2, 4, 0), Aether.AppVersion, null).CoreNewer
            && !new Aether.Updates(null, null, Aether.AppVersion, null).GuiNewer, "Only a newer release counts as an update");
        Check(Aether.PinnedCoreUrl.Contains($"/download/v{Aether.PinnedCoreVersion}/") && !Aether.PinnedCoreUrl.Contains("latest")
            && Aether.PinnedCoreSha256.Length == 64 && Aether.PinnedCoreSha256.All(Uri.IsHexDigit), "Core download is pinned");
        // release.sh ships the aether.exe beside the GUI, so it must be the pinned core (absent in CI: *.exe is ignored).
        var bundledCore = Aether.InstalledCoreVersionAsync(CancellationToken.None).GetAwaiter().GetResult();
        if (bundledCore is not null) Check(bundledCore == Aether.PinnedCoreVersion, "Bundled aether.exe is the pinned version");
        Check(new Aether.Updates(new Version(2, 4, 0), new Version(2, 5, 0), new Version(99, 0, 0), null).Notice == "Update 99.0.0"
            && new Aether.Updates(new Version(2, 4, 0), new Version(2, 5, 0), Aether.AppVersion, null).Notice == "Core update 2.5.0"
            && new Aether.Updates(null, new Version(2, 5, 0), Aether.AppVersion, null).Notice is null,
            "The notice names an app update first, then a core update, but not a missing core");
        string? Marker(string name) => Aether.ReadyMarker(Aether.Presets.First(x => x.Name == name));
        Check(Marker("MASQUE HTTP/2 → Psiphon") == "psiphon is ready" && Marker("Psiphon alone") == "psiphon is ready"
            && Marker("MASQUE → Tor") == "tor is ready" && Marker("Tor alone") == "tor is ready",
            "Psiphon and Tor exits wait for the core ready line");
        Check(Marker("MASQUE") is null && Marker("WireGuard") is null && Marker("Psiphon + WARP") is null && Marker("Tor + WARP") is null,
            "Warp exits, reverse modes included, trust the validated port");
        Check(Aether.IsTunnelDrop("[2026-12-05T14:38:19.088Z WARN  aether] [-] MASQUE tunnel ended: other: tunnel exited: masque: h2 body: connection aborted; reconnecting")
            && Aether.IsTunnelDrop("[-] psiphon lost its tunnel; it is reconnecting")
            && !Aether.IsTunnelDrop("[-] no usable MASQUE gateway found: prober: no clean endpoint found; rescanning shortly"),
            "A live tunnel drop is recognised, scan retries are not");
        Check(Aether.Presets[4].Name == "Tor alone" && Aether.Presets[7].Name == "Psiphon + WARP", "Saved indexes stable");
        Check(Aether.AutoPresets.Any(p => p.Args.Contains("--h2")), "Auto HTTP/2 fallback");
        var requestedPsiphon = new[] { "MASQUE HTTP/2 → Psiphon", "WireGuard → Psiphon", "WARP-in-WARP → Psiphon", "MASQUE-in-MASQUE → Psiphon" };
        Check(Aether.AutoPresets.Length == 13 && requestedPsiphon.All(name => Aether.AutoPresets.Any(p => p.Name == name))
            && Aether.AutoPresets.All(p => p.Name != "MASQUE → Psiphon" && p.Name != "Psiphon alone"),
            "Fresh Auto includes only the four requested Psiphon routes");
        Check(Aether.MenuPresetIndexes.Order().SequenceEqual(Enumerable.Range(0, Aether.Presets.Length)), "Menu includes every stable preset index exactly once");
        Check(Aether.MenuPresetIndexes.Take(Aether.AutoPresets.Length).All(i => !Aether.Presets[i].ManualOnly), "Fast protocols appear first");
        Check(Aether.MenuPresetIndexes.Skip(Aether.AutoPresets.Length).All(i => Aether.Presets[i].ManualOnly), "Manual protocols appear last");
        Check(Aether.NextPresetIndex(Aether.MenuPresetIndexes[^1]) == Aether.MenuPresetIndexes[0]
            && Aether.MenuPresetIndexes.Zip(Aether.MenuPresetIndexes.Skip(1)).All(x => Aether.NextPresetIndex(x.First) == x.Second),
            "Next protocol follows menu order and wraps around");
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var help = Aether.ReadHelpAsync(timeout.Token).GetAwaiter().GetResult();
        Check(help.Contains("--tor") && help.Contains("--psiphon"), "Real bundled core help executes");
        Check(help.Contains("--gool-classic"), "Bundled core supports v2.3 classic gool");
        Check(Aether.Presets[2].Args.Contains("--gool-classic"), "Saved gool keeps WireGuard-in-WireGuard semantics");
        Check(Aether.Presets[21].Args.Split(' ').Contains("--gool"), "New gool appended without shifting saved indexes");
        bool classicRejected = false;
        try { CoreOptions.Parse("[\"--gool-classic\"]", "{}", 300); }
        catch (FormatException) { classicRejected = true; }
        Check(classicRejected, "Classic gool cannot override selected protocol");
        var stats = Aether.ParseStats("0:5:2:21000:1762850000;1:0:3:0:0;999:1:1:1:1");
        Check(stats.Count == 2 && Aether.ParseStats(Aether.FormatStats(stats))[0].AvgMs == 4200
            && stats[0].Verdict == "good" && stats[1].Verdict == "bad" && new ProtocolStat().Verdict == "new" && new ProtocolStat(1).Verdict == "maybe",
            "Protocol stats round-trip and give a verdict");
        var parts = CoreSettingsForm.StatParts(stats[0]);
        Check(parts[0].Color == Palette.Connected && parts[1].Color == Palette.Disconnected && parts[2].Color == Palette.Connected && parts[3].Color == Palette.Connected,
            "Stat numbers carry meaning colors");
        var before = new ProtocolStat(2, 0, 4000, 100);
        Check(before.After(true, 4) is { Ok: 3, Fail: 0, TotalMs: 4004 } && before.After(false, 0) == new ProtocolStat(2, 1, 4000, 100),
            "A connection without internet counts as one failure, not a success");
        Check(Aether.SortByStats([1, 2, 3, 0], new Dictionary<int, ProtocolStat> { [0] = new(5, 1, 9000), [1] = new(0, 3), [3] = new(1, 0, 4000) })
            .SequenceEqual([3, 0, 2, 1]), "Worked protocols lead, untried keep order, only-failed go last");
        {
            int h2 = Array.FindIndex(Aether.Presets, p => p.Name == "MASQUE HTTP/2");
            int wiw = Array.FindIndex(Aether.Presets, p => p.Name == "WARP-in-WARP → Psiphon");
            Check(Aether.SortByStats([h2, wiw], new Dictionary<int, ProtocolStat> { [wiw] = new(3, 0, 9000) })[0] == wiw
                && Aether.SortByStats([h2, wiw], new Dictionary<int, ProtocolStat> { [h2] = new(1, 0, 3000) })[0] == wiw
                && Aether.SortByStats([h2, wiw], new Dictionary<int, ProtocolStat> { [h2] = new(1, 0, 3000), [wiw] = new(0, 2) })[0] == h2,
                "Pinned Psiphon routes lead unless cooling down after failure");
        }
        ApplicationConfiguration.Initialize();
        // Larger text stands in for 125-200% display scaling: the left panel must grow with it, never slide under the log.
        static IEnumerable<Control> All(Control c) => c.Controls.Cast<Control>().SelectMany(x => All(x).Prepend(x));
        static Rectangle InForm(Control c) // bounds in form client coordinates, without needing a shown window
        {
            var r = c.Bounds;
            for (var p = c.Parent; p is not null and not Form; p = p.Parent) r.Offset(p.Location);
            return r;
        }
        Check(Form1.RestoredSize(new Size(810, 600), 96, 144, new Size(1600, 900)) == new Size(1215, 900)
            && Form1.RestoredSize(new Size(1800, 900), 96, 96, new Size(1280, 720)) == new Size(1280, 720),
            "Restored window scales with DPI and fits the current work area");
        foreach (var scale in new[] { 1f, 1.25f, 1.5f, 2f })
        {
            using var main = new Form1();
            main.Font = new Font(main.Font.FontFamily, 9f * scale);
            main.Size = main.MinimumSize;
            main.PerformLayout();
            var connect = InForm(All(main).OfType<Button>().First(b => b.AccessibleName == "Connect securely"));
            var panel = InForm(main.Controls.Find("connectionPanel", true)[0]);
            Check(panel.Contains(connect) && connect.Width >= 200 && connect.Height >= main.LogicalToDeviceUnits(38)
                && Math.Abs(connect.Left + connect.Width / 2 - (panel.Left + panel.Width / 2)) <= 24,
                $"One large Connect button, centered in its panel at {scale:0.#}x text ({connect} in {panel})");
            Check(!All(main).OfType<Button>().Any(b => b.AccessibleName == "Reset order and connect")
                && main.MainMenuStrip!.Items.OfType<ToolStripMenuItem>().SelectMany(m => m.DropDownItems.OfType<ToolStripMenuItem>()).Any(i => i.Text == "&Reset order and connect"),
                $"Reset lives in the Tools menu, not on the main window at {scale:0.#}x text");
        }
        {
            using var main = new Form1();
            var next = All(main).OfType<Button>().First(b => b.AccessibleName == "Next protocol");
            Check(All(main).OfType<ComboBox>().Any(c => c.AccessibleName == "Connection protocol"), "The protocol list is on the main window");
            Check(All(main).OfType<CheckBox>().Any(c => c.AccessibleName == "Full-device TUN mode"), "The full-device TUN toggle is on the main window");
            var seconds = All(main).OfType<NumericUpDown>().First(n => n.AccessibleName == "Auto protocol try seconds");
            var delay = All(main).OfType<CheckBox>().Single(c => c.Text == "Real delay test");
            Check(InForm(delay).Top >= InForm(seconds).Bottom && delay.Checked == Aether.RealDelayTest
                && All(main).OfType<CheckBox>().Select(c => InForm(c).Right).Distinct().Count() == 1,
                "Delay follows Auto retry, reflects the saved preference and aligns with the other switches");
            Check(!next.Enabled && seconds.Minimum == 5 && seconds.Maximum == 3600
                && seconds.Value >= seconds.Minimum && seconds.Value <= seconds.Maximum,
                "Next protocol starts disabled and Auto try seconds are editable");
        }
        {
            // After showing then hiding the log, every control fits while connecting, with no scrolling.
            using var main = new Form1();
            var toggle = All(main).OfType<CheckBox>().First(c => c.Text == "Show latest activity");
            Check(All(main).OfType<Button>().Any(b => b.Text == "Copy log"), "Activity log has a copy button");
            Check(Diagnostics.Redact("token=abc123 Authorization: Bearer xyz https://u:hunter2@h/?key=k9 SNI chatgpt.com")
                is var r && !r.Contains("abc123") && !r.Contains("xyz") && !r.Contains("hunter2") && !r.Contains("k9") && r.Contains("chatgpt.com"),
                "Copied activity log hides passwords and tokens but keeps the rest");
            {
                var masque = Aether.Presets[0];
                Check(!Aether.CreateStartInfo(masque, new()).ArgumentList.Contains("--route-direct"), "Iranian sites direct is off by default");
                Aether.DirectIran = true;
                var direct = Aether.CreateStartInfo(masque, new()).ArgumentList.ToList();
                var expert = Aether.CreateStartInfo(masque, CoreOptions.Parse("[\"--routes\",\"r.txt\"]", "{}", 300)).ArgumentList;
                Aether.DirectIran = false;
                Check(direct[direct.IndexOf("--route-direct") + 1] == Aether.IranDirectRoutes && expert.Count(a => a == "--route-direct") == 0,
                    "Iranian sites direct reaches the core unless an expert routing setting is given");
            }
            Check(Aether.DefaultTrySecs == 30 && Aether.MigrateTrySecs(60, false) == 30 && Aether.MigrateTrySecs(60, true) == 60 && Aether.MigrateTrySecs(45, false) == 45,
                "Try time defaults to 30s; a saved old default of 60s moves to 30s once, other values stay");
            Check(Aether.SwitchedSni("[2026-12-19T13:30:46Z WARN  aether::modes::masque] [-] the scan reached gateways only with the server name github.com; switching to it") == "github.com"
                && Aether.SwitchedSni("[-] the scan reached gateways only with the stun opener; switching to it") is null
                && Aether.SwitchedSni("[+] selected MASQUE gateway 1.2.3.4:443") is null,
                "The server name the core switched to is remembered, an opener switch is not");
            {
                // A file this user may not read, as an elevated (TUN mode) core leaves it: the core must move elsewhere.
                var dir = Directory.CreateTempSubdirectory("aether-state-").FullName;
                var file = Path.Combine(dir, "aether-masque.toml");
                File.WriteAllText(file, "x");
                Check(Aether.StateDirFor(dir, "fallback") == dir, "Readable core files stay beside the app");
                var info = new FileInfo(file);
                var acl = info.GetAccessControl();
                var me = System.Security.Principal.WindowsIdentity.GetCurrent().User!;
                acl.AddAccessRule(new System.Security.AccessControl.FileSystemAccessRule(me,
                    System.Security.AccessControl.FileSystemRights.ReadData, System.Security.AccessControl.AccessControlType.Deny));
                info.SetAccessControl(acl);
                Check(Aether.StateDirFor(dir, "fallback") == "fallback", "Unreadable core files move the core to this user's folder");
                acl.RemoveAccessRule(new System.Security.AccessControl.FileSystemAccessRule(me,
                    System.Security.AccessControl.FileSystemRights.ReadData, System.Security.AccessControl.AccessControlType.Deny));
                info.SetAccessControl(acl);
                Directory.Delete(dir, true);
            }
            toggle.Checked = true; main.PerformLayout();
            toggle.Checked = false;
            All(main).OfType<ProgressBar>().First().Visible = true;
            main.PerformLayout();
            var showLog = InForm(All(main).OfType<CheckBox>().First(c => c.Text == "Show latest activity"));
            Check(showLog.Bottom <= InForm(main.Controls.Find("connectionPanel", true)[0]).Bottom - 8, $"All controls fit while connecting ({showLog.Bottom} vs panel {InForm(main.Controls.Find("connectionPanel", true)[0]).Bottom})");
        }
        {
            // The log and the controls follow the window: under the controls when narrow, beside them when wide.
            using var main = new Form1();
            var toggle = All(main).OfType<CheckBox>().First(c => c.Text == "Show latest activity");
            toggle.Checked = false; toggle.Checked = true;
            var log = main.Controls.Find("logPanel", true)[0];
            var card = main.Controls.Find("connectionPanel", true)[0];
            var shots = Environment.GetEnvironmentVariable("AETHER_SHOT_DIR");
            if (shots is not null) { main.Show(); Application.DoEvents(); }
            foreach (var (w, h) in new[] { (400, 360), (460, 760), (600, 960), (740, 960), (1000, 700), (1600, 960), (460, 960) })
            {
                main.Size = new Size(w, h); main.PerformLayout(); Application.DoEvents();
                Rectangle l = InForm(log), p = InForm(card), c = InForm(All(main).First(x => x.AccessibleName == "Connection protocol"));
                bool wide = w >= 1000, tall = h >= 900;
                Check(l.Right <= p.Right && c.Right <= p.Right && log.Height >= 140
                    && (wide ? l.Left > c.Right && Math.Abs(l.Bottom - p.Bottom) <= 4 : l.Top > c.Bottom && l.Width >= p.Width - 50)
                    && (!tall || Math.Abs(l.Bottom - p.Bottom) <= 4), $"The log follows a {w}x{h} window (log {l}, panel {p})");
                if (shots is null) continue;
                using var shot = new Bitmap(main.Width, main.Height);
                main.DrawToBitmap(shot, new Rectangle(Point.Empty, main.Size));
                shot.Save(Path.Combine(shots, $"size-{w}x{h}.png"));
            }
            main.Close();
        }
        {
            using var main = new Form1();
            var cards = All(main).OfType<TableLayoutPanel>().Single(t => t.AccessibleName == "Connected protocol stats");
            Check(!cards.Visible && cards.Controls.OfType<TableLayoutPanel>().Count() == 1 && cards.Controls.OfType<Button>().Count() == 2, "One stats card and the Ping and New scan buttons, hidden until connected");
            var dir = Environment.GetEnvironmentVariable("AETHER_SHOT_DIR");
            if (dir is not null)
            {
                cards.Visible = true;
                main.Show(); Application.DoEvents();
                using var shot = new Bitmap(main.Width, main.Height);
                main.DrawToBitmap(shot, new Rectangle(Point.Empty, main.Size));
                shot.Save(Path.Combine(dir, "main-cards.png"));
                main.Close();
            }
        }
        using (var exitForm = new Form1())
        {
            var showExit = typeof(Form1).GetMethod("ShowExit", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!;
            showExit.Invoke(exitForm, new object[] { new ExitInfo("104.28.214.161", "DE", "FRA", 448, true) });
            var fields = System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic;
            var text = (Label)typeof(Form1).GetField("exitText", fields)!.GetValue(exitForm)!;
            var flag = (PictureBox)typeof(Form1).GetField("exitFlag", fields)!.GetValue(exitForm)!;
            var panel = (FlowLayoutPanel)typeof(Form1).GetField("exitPanel", fields)!.GetValue(exitForm)!;
            Check(text.Text == "" && !text.Visible, "Exit badge contains no IP or technical text");
            Check(panel.Parent is TableLayoutPanel header && header.GetColumn(panel) == 1
                && header.Controls.OfType<Label>().Any(label => label.AccessibleName == "Connection status: Disconnected"),
                "Exit flag is in the right-hand column of the connection status header");
            Check(flag.Image is not null && flag.AccessibleName == "Exit country: Germany"
                && panel.AccessibleName == "Exit country: Germany", "Exit badge uses flag with country-only accessibility");
        }
        Check(Aether.TorBootstrapProgress("[notice] Bootstrapped 43% (loading): Loading") == 43
            && Aether.TorBootstrapProgress("tor reaching the network: 15%") == 15
            && Aether.TorBootstrapProgress("[INFO aether::tor] tor reaching the network: 100%") == 100
            && Aether.TorBootstrapProgress("tor reaching the network: 101%") is null
            && Aether.TorBootstrapProgress("Bootstrapped 100% (done)") == 100
            && Aether.TorBootstrapProgress("Bootstrapped 0%") == 0
            && Aether.TorBootstrapProgress("Bootstrapped 101%") is null
            && Aether.TorBootstrapProgress("download 43%") is null, "Tor bootstrap percentages validated");
        Check(Form1.LogColor("Could not start the core") == Palette.Disconnected, "Errors are red in the log");
        Check(Form1.LogColor("Switching to WireGuard") == Palette.Connecting, "Route switches are amber in the log");
        Check(Form1.LogColor("Connected: MASQUE") == Palette.Connected, "Connections are green in the log");
        Check(Form1.LogColor("Disconnected") == Color.Black, "Disconnected is not mistaken for connected");
        Check(Form1.PingColor(120) == Palette.Connected && Form1.PingColor(500) == Palette.Connecting
            && Form1.PingColor(900) == Palette.Disconnected && Form1.PingColor(null) == Palette.Disconnected, "Ping colors follow the thresholds");
        Check(Form1.LightColorAt(0).ToArgb() == Form1.LightColors[0].ToArgb() && Form1.LightColorAt(0.2).ToArgb() == Form1.LightColors[1].ToArgb()
            && Form1.LightColorAt(1).ToArgb() == Form1.LightColors[0].ToArgb() && Form1.LightColorAt(0.1).ToArgb() != Form1.LightColors[0].ToArgb(),
            "Connecting colors start, step and wrap around smoothly");
        Check(Aether.ValidTestUrl("https://www.cloudflare.com/cdn-cgi/trace") is null && Aether.ValidTestUrl("ftp://x") is not null
            && Aether.ValidTestUrl("gstatic.com") is not null, "Delay test URL must be absolute http(s)");
        Check(Aether.HealthCheckUrls("https://www.cloudflare.com/cdn-cgi/trace").Select(u => new Uri(u).Host)
            .SequenceEqual(["www.cloudflare.com", "www.google.com", "www.msftconnecttest.com"])
            && Aether.HealthCheckUrls("https://www.google.com/generate_204").Count() == 2,
            "Health check tries the selected URL then independent hosts without duplicates");
        Check(!Aether.DefaultRealDelayTest && !Aether.ParseRealDelayTest(null) && !Aether.ParseRealDelayTest(0)
            && !Aether.ParseRealDelayTest("1") && Aether.ParseRealDelayTest(1), "Real delay test is disabled by default");
        {
            // The Auto order list must really draw the stats: a "good" protocol shows its green verdict.
            using var withStats = new CoreSettingsForm(new(), null, null, stats);
            var list = All(withStats).OfType<CoreSettingsForm.StatsListBox>().Single();
            ((TabControl)withStats.Controls[0]).SelectedIndex = 1;
            withStats.Show();
            Application.DoEvents();
            using var shot = new Bitmap(list.Width, list.Height);
            list.DrawToBitmap(shot, new Rectangle(Point.Empty, list.Size));
            var dir = Environment.GetEnvironmentVariable("AETHER_SHOT_DIR");
            if (dir is not null) shot.Save(Path.Combine(dir, "auto-order.png"));
            var green = 0;
            for (var x = 0; x < shot.Width; x++)
                for (var y = 0; y < shot.Height; y++)
                    if (shot.GetPixel(x, y).ToArgb() == Palette.Connected.ToArgb()) green++;
            withStats.Close();
            Check(green > 0, "Auto order list draws per-protocol stats");
        }
        using (var countryForm = new CoreSettingsForm(countryOptions))
        {
            var selector = All(countryForm).OfType<ComboBox>().Single(c => c.AccessibleName == "Psiphon server country");
            Check(selector.DropDownStyle == ComboBoxStyle.DropDownList && ((Psiphon.Country)selector.SelectedItem!).Code == "DE", "Country selector restores saved choice");
        }
        using (var sniForm = new CoreSettingsForm(sniOptions))
        {
            var selector = All(sniForm).OfType<ComboBox>().Single(c => c.AccessibleName == "MASQUE server name (SNI)");
            var autoSni = All(sniForm).OfType<CheckBox>().Single(c => c.Text.StartsWith("Auto random SNI"));
            Check(selector.DropDownStyle == ComboBoxStyle.DropDown && selector.Text == "chatgpt.com"
                && selector.Items.Count >= CoreOptions.MasqueSniSuggestions.Length && autoSni.Checked,
                "MASQUE SNI selector restores saved choice and auto rotation");
        }
        using var settings = new CoreSettingsForm(new());
        var delayUrl = All(settings).OfType<ComboBox>().Single(c => c.AccessibleName == "Delay test URL");
        Check(delayUrl.Enabled && !All(settings).OfType<CheckBox>().Any(c => c.AccessibleName == "Real delay test"),
            "Settings keeps the editable URL but not the delay toggle");
        var release = new Version(1, 0, 29);
        Check(ReleaseNotes.ForVersion(release).Contains("آزمایش تأخیر واقعی", StringComparison.Ordinal) && ReleaseNotes.ForVersion(new Version(1, 0, 0)).Length == 0,
            "Bundled notes match the installed version only");
        Check(ReleaseNotes.ShouldShow(release, "1.0.28", true) && ReleaseNotes.ShouldShow(release, null, true)
            && !ReleaseNotes.ShouldShow(release, null, false) && !ReleaseNotes.ShouldShow(release, "1.0.29", true)
            && !ReleaseNotes.ShouldShow(release, "1.0.30", true), "Notes appear on upgrades, not on fresh installs, repeat launches or downgrades");
        foreach (var size in new[] { new Size(520, 460), new Size(800, 650), new Size(1200, 800) })
        {
            settings.Size = size; settings.PerformLayout();
            Check(settings.Controls[0].Width > 0 && settings.Controls[0].Height > 0, "Settings layout " + size);
        }
        AppearanceChecks.Run(Check);
        Console.WriteLine("All core checks passed. No tunnel or system proxy was started.");
    }
}
