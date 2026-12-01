using System.Text;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Testcontainers.PostgreSql;
using Winche.Assets;
using Winche.Assets.AspNetCore;
using Winche.Auth.AspNetCore;
using Winche.Auth.DependencyInjection;
using Winche.Core;
using Winche.Database.AspNetCore.DependencyInjection;
using Winche.Database.AspNetCore.Rest.DependencyInjection;
using Winche.Database.AspNetCore.WebSockets.DependencyInjection;
using Winche.Database.Constants;
using Winche.Database.DependencyInjection;
using Winche.Rules;
using Winche.Rules.Text;
using Winche.Storage.AspNetCore.DependencyInjection;
using Winche.Storage.AspNetCore.Rest.DependencyInjection;
using Winche.Storage.Constants;
using Winche.Storage.DependencyInjection;
using Winche.Storage.FileSystem;
using Winche.Storage.S3.DependencyInjection;
using Winche.Webhooks;
using Winche.Storage.Interfaces;

namespace Winche.Cli.Emulator;

internal sealed record EmulatorOptions
{
    public int Port { get; init; } = 9090;
    public string Host { get; init; } = "localhost";
    /// <summary>An existing Postgres to use; null starts a temporary one in Docker.</summary>
    public string? ConnectionString { get; init; }
    /// <summary>Where stored files go; null uses a temporary folder.</summary>
    public string? DataDirectory { get; init; }
    public string? DatabaseRules { get; init; }
    public string? StorageRules { get; init; }
    public string? AssetsRules { get; init; }
    public string? RealtimeRules { get; init; }
    /// <summary>An assets folder to publish at start and again whenever it's saved, to <see cref="AssetsChannel"/>.</summary>
    public string? Assets { get; init; }
    public string AssetsChannel { get; init; } = "production";
    public bool Quiet { get; init; }
    /// <summary>Show the servers' own logs (information and up).</summary>
    public bool Verbose { get; init; }
    /// <summary>A functions folder to deploy at start and again whenever it's saved.</summary>
    public string? Functions { get; init; }
    /// <summary>Console pages built from their own projects: their build output is deployed with the functions.</summary>
    public IReadOnlyList<BuiltPage> Pages { get; init; } = [];
    /// <summary>winche.json's plugins, installed beside the functions folder's code (from npm, as on the server).</summary>
    public Dictionary<string, PluginConfig>? Plugins { get; init; }
    /// <summary>The deno program for functions.</summary>
    public string? DenoPath { get; init; }
    /// <summary>Integrity for every product: off, monitor (the default) or enforce. Any proof gets a token here.</summary>
    public string Integrity { get; init; } = "monitor";
    /// <summary>The project id apps see in /.well-known/winche.</summary>
    public string ProjectId { get; init; } = "demo";
}

/// <summary>
/// <c>winche emulators</c>: Winche.Database (REST and live WebSocket), Winche.Storage, Auth and Functions in one local
/// process, on a temporary Postgres, with the rules files applied and reloaded when they change, and sign-in by
/// unsigned test tokens (<see cref="TestTokens"/>).
/// </summary>
internal sealed class EmulatorHost : IAsyncDisposable
{
    private readonly WebApplication _app;
    private readonly PostgreSqlContainer? _postgres;
    private readonly string? _tempData;
    private readonly List<FileSystemWatcher> _watchers = [];
    private readonly TextWriter _out;

    public string BaseUrl { get; }

    /// <summary>Functions' email here: printed and kept, never sent.</summary>
    internal EmulatorEmail Email { get; private init; } = null!;
    public string ConnectionString { get; }
    public string DataDirectory { get; }
    public bool TemporaryDatabase => _postgres is not null;
    internal IServiceProvider Services => _app.Services;

    private EmulatorHost(WebApplication app, PostgreSqlContainer? postgres, string? tempData, string baseUrl, string connection, string data, TextWriter output)
    {
        _app = app;
        _postgres = postgres;
        _tempData = tempData;
        BaseUrl = baseUrl;
        ConnectionString = connection;
        DataDirectory = data;
        _out = output;
    }

    public static async Task<EmulatorHost> StartAsync(EmulatorOptions options, TextWriter output, CancellationToken ct)
    {
        var databaseRules = Load(options.DatabaseRules, "database", output);
        var storageRules = Load(options.StorageRules, "storage", output);
        var assetsRules = Load(options.AssetsRules, "assets", output);
        var realtimeRules = Load(options.RealtimeRules, "realtime", output);

        PostgreSqlContainer? postgres = null;
        var connection = options.ConnectionString;
        if (connection is null)
        {
            output.WriteLine("Starting a temporary Postgres in Docker…");
            var pg = new PostgreSqlBuilder("postgres:17-alpine").WithDatabase("winche");
            if (!options.Verbose) pg = pg.WithLogger(Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance);
            postgres = pg.Build();
            try
            {
                await postgres.StartAsync(ct);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                await postgres.DisposeAsync();
                throw new CliException($"Couldn't start Postgres in Docker ({ex.Message.Split('\n')[0]}). Start Docker, or pass --pg <connection string>.");
            }
            connection = postgres.GetConnectionString();
        }

        var tempData = options.DataDirectory is null ? Directory.CreateTempSubdirectory("winche-emulator-").FullName : null;
        var data = options.DataDirectory ?? tempData!;
        Directory.CreateDirectory(data);
        string baseUrl = "";

        var builder = WebApplication.CreateBuilder(new WebApplicationOptions
        {
            Args = [],
            ApplicationName = typeof(EmulatorHost).Assembly.GetName().Name,   // hosting loads startup code by this name
            EnvironmentName = "Development",
            ContentRootPath = data,   // not the user's folder: its appsettings aren't ours
        });
        // Kestrel can't pick a free port (0) for "localhost": use its IPv4 address then.
        var bind = options.Port == 0 && options.Host == "localhost" ? "127.0.0.1" : options.Host;
        builder.WebHost.UseUrls($"http://{bind}:{options.Port}");
        builder.Logging.ClearProviders();
        builder.Logging.AddSimpleConsole(o => o.SingleLine = true);
        builder.Logging.SetMinimumLevel(options.Verbose ? LogLevel.Information : LogLevel.Warning);
        if (!options.Verbose)
        {
            builder.Logging.AddFilter("Microsoft", LogLevel.Error);
            builder.Logging.AddFilter("Microsoft.EntityFrameworkCore", LogLevel.None);   // a first start's migration probe "fails" by design
        }

        // Winche Auth: real sign-up and sign-in (/auth/v1), users in the console's Authentication tab. Its tokens are
        // checked; anything else that looks like a JWT is still taken as-is (`winche emulators token`), as before.
        // A random port (0) isn't known until the server starts: links are rewritten to the real address when printed.
        var issuer = options.Port == 0 ? "http://winche-emulator" : $"http://{options.Host}:{options.Port}";
        builder.Services.AddWincheAuth(o =>
        {
            o.ConnectionString = connection;
            o.Issuer = issuer;
            o.UseSettings();   // sign-in methods, lifetimes and email changeable in the console
            o.EmailPassword(p => p.MinLength = 6);
            o.Anonymous();
            o.Email(e => e.AppName = "Winche emulator");
            o.Mfa(m => m.Issuer = "Winche emulator");
            // Fake ID tokens from `winche emulators idtoken google|apple <email>` (aud "winche-emulator").
            o.Google(g => { g.Audiences = [TestTokens.IdTokenAudience]; g.AllowUnsignedTokensForTesting = true; });
            o.Apple(a => { a.Audiences = [TestTokens.IdTokenAudience]; a.AllowUnsignedTokensForTesting = true; });   // nothing is sent: links are printed (EmulatorEmailSender)
        });
        builder.Services.AddSingleton<Winche.Auth.Email.IAuthEmailSender>(new EmulatorEmailSender(output, issuer, () => baseUrl));
        // Settings the console can change (trusted providers and token mapping among them), kept in the emulator's database.
        builder.Services.AddWincheConfig(o =>
        {
            o.ConnectionString = connection;
            o.MasterKey = "winche-emulator-local-only-master-key-0123456789";
            o.PollInterval = TimeSpan.FromSeconds(2);
        });
        builder.Services.AddAuthentication().AddWincheTokens(t => t.TrustWincheAuth().UseSettings());
        // Who is calling, for every package: a Winche Auth token, else an unsigned test token (winche emulators token).
        builder.Services.AddWincheCaller(async http => await WincheClaims.FromAsync(http) ?? TestTokens.Claims(http));

        builder.Services.AddWincheHooks(o => o.ConnectionString = connection);   // webhooks and ready-made actions
        // Functions (JS/TS on Deno), with @winche-technologies/winche-admin acting with the server's rights; callables at /functions/v1/call/{name}.
        var integrity = new EmulatorIntegrity(options.Integrity, output, options.Quiet);
        var email = new EmulatorEmail(output, options.Quiet);
        builder.Services.AddSingleton<Winche.Functions.IFunctionEmail>(email);   // email.send: kept here, never sent
        Winche.Functions.ServiceCollectionExtensions.AddWincheFunctions(builder.Services, o =>
        {
            o.ConnectionString = connection;
            o.AppProof = integrity.ProofOf;   // ctx.app, and integrity: true callables
            o.DenoPath = options.DenoPath;
            o.SyncInterval = TimeSpan.FromSeconds(1);
        });
        Winche.Functions.Database.DatabaseFunctionsExtensions.AddWincheFunctionsForDatabase(builder.Services);
        Winche.Functions.Storage.StorageFunctionsExtensions.AddWincheFunctionsForStorage(builder.Services);
        Winche.Functions.Auth.AuthFunctionsExtensions.AddWincheFunctionsForAuth(builder.Services);
        Winche.Functions.Assets.AssetsFunctionsExtensions.AddWincheFunctionsForAssets(builder.Services);
        Winche.Functions.Realtime.RealtimeFunctionsExtensions.AddWincheFunctionsForRealtime(builder.Services);
        builder.Services.AddWincheDatabase(o =>
        {
            o.ConnectionString = connection;
            o.UseRules(databaseRules);
            o.KeepHistory(TimeSpan.FromDays(7));   // the console's History tab
            o.LogRequests(r => r.SuccessSampleRate = 1.0);   // the Logs Explorer: every request, not a sample
            o.UseSettings();   // Database → Settings: indexes, expiry, limits
            o.UseHooks(h => h.PublishChanges());   // document changes for hooks and functions
        }).AddWincheDatabaseWsApi(ws => ws.UseSettings());
        builder.Services.AddWincheStorage(o =>
        {
            o.ConnectionString = connection;
            o.UseRules(storageRules);
            o.LogRequests(r => r.SuccessSampleRate = 1.0);
            o.UseSettings();   // Storage → Settings: size limit, clean-up, moving files
            o.AllowS3Locations();   // … to an S3 or S3-compatible bucket
            o.UseHooks(h => h.PublishChanges());
            // Files in the data folder, through signed URLs on the emulator itself — the same package apps use.
            o.UseFileSystemArchive(fs =>
            {
                fs.Root = Path.Combine(data, "storage");
                fs.RoutePrefix = "/files/v1/signed";   // as on Winche Server
            });
        });
        // Assets: the assets folder published as releases on its channel (again on every save), in the data folder.
        builder.Services.AddWincheAssets(o =>
        {
            o.ConnectionString = connection;
            o.UseRules(assetsRules);
            o.UseArchive(sp => sp.GetRequiredService<FileSystemArchive>());
        });
        // Realtime: lists, channels and presence over their own socket, in the same Postgres.
        Winche.Realtime.ServiceCollectionExtensions.AddWincheRealtime(builder.Services, o =>
        {
            o.ConnectionString = connection;
            o.UseRules(realtimeRules);
        });
        Winche.Realtime.AspNetCore.RealtimeSocketExtensions.AddWincheRealtimeWsApi(builder.Services);
        builder.Services.AddCors(c => c.AddDefaultPolicy(p => p.AllowAnyOrigin().AllowAnyHeader().AllowAnyMethod()));

        var app = builder.Build();
        // The project's address, as on Winche Server: /projects/<id>/… (the root answers too, for apps set up before).
        app.UsePathBase($"/projects/{options.ProjectId}");
        app.UseCors();
        if (!options.Quiet) app.Use(RequestLog(output));
        app.UseWebSockets();
        app.UseWincheWsQueryToken();
        app.UseWincheCaller();
        if (integrity.Mode != "off") app.Use(integrity.Gate);
        integrity.Map(app);
        email.Map(app);
        await app.InitializeWincheDatabaseAsync();
        app.MapWincheDatabaseWsApi();
        app.MapWincheDatabaseRestApi();
        await app.InitializeWincheStorageAsync();
        app.MapWincheStorageRestApi();
        app.MapWincheStorageFileSystem();
        app.MapWincheAuth();
        Winche.Functions.FunctionsEndpoints.MapWincheFunctions(app);
        app.MapWincheAssets();
        Winche.Realtime.AspNetCore.RealtimeSocketExtensions.MapWincheRealtimeWsApi(app);
        // GET /.well-known/winche, for winche configure: every service runs here; any app id is taken as given (the
        // emulators keep no list of apps).
        var authOptions = app.Services.GetService<Winche.Auth.WincheAuthOptions>();
        app.MapWincheAppSetup(http => new WincheAppSetup(options.ProjectId, null, WincheAppSetup.BaseUrlOf(http.Request),
            [new("database", "/documents/v1", "/documents/v1/ws"), new("storage", "/files/v1"), new("auth", "/auth/v1"), new("functions", "/functions/v1"), new("assets", "/assets/v1"),
             new("realtime", "/realtime/v1", "/realtime/v1/ws")],
            [.. (authOptions?.IdentityProviders ?? []).Select(p => new WincheAppSetupProvider(p.Name, p.Kind, p.DisplayName ?? p.Name, [.. p.Audiences]))],
            http.Request.Query["app"].FirstOrDefault() is { Length: > 0 } appId ? new WincheAppSetupApp(appId, appId) : null));

        try
        {
            await app.StartAsync(ct);
        }
        catch (IOException ex)
        {
            await app.DisposeAsync();
            if (postgres is not null) await postgres.DisposeAsync();
            throw new CliException($"Can't listen on {options.Host}:{options.Port} ({ex.Message}). Try --port.");
        }

        var address = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.First();
        baseUrl = address.Replace("127.0.0.1", "localhost").Replace("[::1]", "localhost").TrimEnd('/');

        var host = new EmulatorHost(app, postgres, tempData, baseUrl, connection, data, output) { ProjectUrl = $"{baseUrl}/projects/{options.ProjectId}", IntegrityMode = integrity.Mode, Email = email };
        host.Watch(options.DatabaseRules, WincheDatabaseKeys.RuleEngine);
        host.Watch(options.StorageRules, WincheStorageKeys.RULE_ENGINE_KEY);
        host.Watch(options.AssetsRules, AssetsServiceCollectionExtensions.RulesKey);
        host.Watch(options.RealtimeRules, Winche.Realtime.ServiceCollectionExtensions.RulesKey);
        if (options.Assets is { } assets) await host.WatchAssetsAsync(assets, options.AssetsChannel);
        if (options.Functions is { } folder) await host.WatchFunctionsAsync(folder, options.Pages, options.Plugins, ct);
        return host;
    }

    /// <summary>The project's address, as on Winche Server (<c>…/projects/&lt;id&gt;</c>): what apps use as their base URL.</summary>
    public string ProjectUrl { get; private init; } = "";

    /// <summary>How Integrity treats requests here (--integrity).</summary>
    public string IntegrityMode { get; private init; } = "monitor";

    public void PrintBanner(string? databaseRules, string? storageRules, string? assetsRules = null, string? realtimeRules = null)
    {
        var rules = string.Join(", ", new[] { databaseRules, storageRules, assetsRules, realtimeRules }.Where(r => r is not null).Select(r => Path.GetFileName(r!)));
        _out.WriteLine();
        _out.WriteLine($"Winche emulator is running{(rules.Length > 0 ? $" — rules from {rules}, reloaded on save" : " — no rules files, so everything is denied")}");
        _out.WriteLine();
        _out.WriteLine($"  Project           {ProjectUrl}   (apps' base URL)");
        _out.WriteLine($"  Database (REST)   {ProjectUrl}/documents/v1");
        _out.WriteLine($"  Database (live)   {ProjectUrl.Replace("http", "ws")}/documents/v1/ws");
        _out.WriteLine($"  Storage           {ProjectUrl}/files/v1");
        _out.WriteLine($"  Auth              {ProjectUrl}/auth/v1   (sign up, sign in, anonymous; or `winche emulators token <uid>`)");
        _out.WriteLine($"  Functions         {ProjectUrl}/functions/v1/call/<name>   (from the functions folder; winche functions init makes one)");
        _out.WriteLine($"  Assets            {ProjectUrl}/assets/v1/channels/<channel>   (the assets folder, on save; winche assets init makes one)");
        _out.WriteLine($"  Realtime          {ProjectUrl.Replace("http", "ws")}/realtime/v1/ws   (lists, channels, presence; realtime.rules)");
        _out.WriteLine($"  Email             {ProjectUrl}/emulator/v1/emails   (functions' email.send: kept here, never sent)");
        _out.WriteLine($"  Integrity         {IntegrityMode switch { "enforce" => "enforced: requests without a token are refused", "off" => "off", _ => "monitored: tokens read, never required" }}   (any proof gets a token here; --integrity off|monitor|enforce)");
        _out.WriteLine($"  Postgres          {(TemporaryDatabase ? "temporary (gone when the emulator stops)" : "the one you passed with --pg")}");
        _out.WriteLine();
        _out.WriteLine("  Sign in as anyone with an unsigned token:");
        _out.WriteLine("    Authorization: Bearer $(winche emulators token u1 role=admin)");
        _out.WriteLine();
    }

    private static RuleSet Load(string? file, string subsystem, TextWriter output)
    {
        if (file is null) return new RuleSet([]);
        try
        {
            return RuleText.ParseRuleSet(File.ReadAllText(file));
        }
        catch (RuleSyntaxException ex)
        {
            throw new CliException($"{Path.GetFileName(file)}:{ex.Line}:{ex.Column}: {ex.Reason}");
        }
        catch (FileNotFoundException)
        {
            output.WriteLine($"! {file} not found: {subsystem} allows nothing until it exists.");
            return new RuleSet([]);
        }
    }

    /// <summary>
    /// The functions' secrets for the emulator: <c>.secrets.local</c> in the functions folder (NAME=value lines), loaded at
    /// start and when it's saved. Secrets no longer in it are removed. The file is never deployed.
    /// </summary>
    private async Task LoadSecretsAsync(string folder, bool first)
    {
        var secrets = _app.Services.GetRequiredService<Winche.Functions.FunctionSecrets>();
        var problems = new List<string>();
        Dictionary<string, string> values;
        try { values = FunctionsFolder.ReadSecrets(Path.Combine(folder, FunctionsFolder.SecretsFile), problems); }
        catch (IOException) { return; }   // being written: the next change event reads it
        foreach (var p in problems) _out.WriteLine($"{DateTime.Now:HH:mm:ss} ✗ {p}");
        foreach (var (name, value) in values) await secrets.SetAsync(name, value, "emulator");
        foreach (var old in await secrets.ListAsync(null))
            if (old.IsSet && !values.ContainsKey(old.Name)) await secrets.RemoveAsync(old.Name);
        if (values.Count > 0 || !first) _out.WriteLine($"{DateTime.Now:HH:mm:ss} {(first ? "🔑" : "↻")} secrets from {FunctionsFolder.SecretsFile}: {(values.Count == 0 ? "none" : string.Join(", ", values.Keys.Order(StringComparer.Ordinal)))}");
    }

    /// <summary>Deploys the functions folder now and whenever a file in it is saved; a broken save leaves the last good version running.</summary>
    private async Task WatchFunctionsAsync(string folder, IReadOnlyList<BuiltPage> pages, Dictionary<string, PluginConfig>? plugins, CancellationToken ct)
    {
        var functions = _app.Services.GetRequiredService<Winche.Functions.WincheFunctions>();
        var name = Path.GetFileName(folder);
        var gate = new SemaphoreSlim(1, 1);
        string? last = null;
        async Task DeployAsync(bool first)
        {
            await gate.WaitAsync();
            try
            {
                var files = FunctionsFolder.Read(folder);
                PageBuilds.AddTo(files, pages);
                var resources = FunctionsFolder.HashResources(folder);
                var fingerprint = System.Text.Json.JsonSerializer.Serialize(new { files, resources = resources.ToDictionary(a => a.Key, a => a.Value.Entry.Hash) });
                if (fingerprint == last) return;
                last = fingerprint;
                var missing = (await functions.MissingResourcesAsync([.. resources.Values.Select(a => a.Entry.Hash)])).ToHashSet();
                foreach (var (_, (entry, file)) in resources)
                    if (missing.Remove(entry.Hash)) await functions.PutResourceAsync(await File.ReadAllBytesAsync(file), entry.Hash);
                var installs = plugins is null ? null : await functions.ResolveDeployPluginsAsync(
                    [.. plugins.Select(p => new Winche.Functions.PluginRequest(p.Key, p.Value.Package ?? "", p.Value.Version, p.Value.Settings))], "emulator");
                var d = await functions.DeployAsync(files, first ? $"{name}/ at start" : $"{name}/ saved", "emulator",
                    resources: resources.ToDictionary(a => a.Key, a => a.Value.Entry), plugins: installs);
                _out.WriteLine($"{DateTime.Now:HH:mm:ss} {(first ? "λ" : "↻")} functions v{d.Version}: {(d.Functions.Count == 0 ? "none exported" : string.Join(", ", d.Functions.Select(f => $"{f.Name} ({f.Trigger.Describe()})")))}"
                    + (resources.Count == 0 ? "" : $" · {resources.Count} resource{(resources.Count == 1 ? "" : "s")}"));
            }
            catch (Winche.Functions.FunctionDeployException ex)
            {
                _out.WriteLine($"{DateTime.Now:HH:mm:ss} ✗ functions: {ex.Message} (the last good version keeps running)");
                foreach (var p in ex.Problems) _out.WriteLine("    " + p.Replace("\n", "\n    "));
            }
            catch (Exception ex) when (ex is Winche.Functions.FunctionsUnavailableException or CliException)
            {
                _out.WriteLine($"{DateTime.Now:HH:mm:ss} ✗ functions: {ex.Message}");
            }
            finally { gate.Release(); }
        }
        await LoadSecretsAsync(folder, first: true);
        await DeployAsync(first: true);
        var watcher = new FileSystemWatcher(folder) { IncludeSubdirectories = true, NotifyFilter = NotifyFilters.LastWrite | NotifyFilters.FileName | NotifyFilters.Size };
        CancellationTokenSource? pending = null;
        var debounce = new object();
        void Changed(object? _, FileSystemEventArgs e)
        {
            if (Path.GetFileName(e.FullPath) == FunctionsFolder.SecretsFile) { _ = LoadSecretsAsync(folder, first: false); return; }
            if (e.FullPath.Contains($"{Path.DirectorySeparatorChar}.")) return;   // .winche/, editors' temp files
            CancellationTokenSource cts;
            lock (debounce) { pending?.Cancel(); pending = cts = new CancellationTokenSource(); }
            _ = Task.Delay(300, cts.Token).ContinueWith(t => { if (!t.IsCanceled) _ = DeployAsync(first: false); }, TaskScheduler.Default);
        }
        watcher.Changed += Changed;
        watcher.Created += Changed;
        watcher.Deleted += Changed;
        watcher.Renamed += (s, e) => Changed(s, e);
        watcher.EnableRaisingEvents = true;
        _watchers.Add(watcher);
        // Pages built from their own projects: their output (e.g. npm run watch) is deployed as it changes.
        foreach (var page in pages)
        {
            Directory.CreateDirectory(page.OutputPath);
            var built = new FileSystemWatcher(page.OutputPath) { IncludeSubdirectories = true, NotifyFilter = NotifyFilters.LastWrite | NotifyFilters.FileName | NotifyFilters.Size };
            built.Changed += Changed;
            built.Created += Changed;
            built.Deleted += Changed;
            built.Renamed += (s, e) => Changed(s, e);
            built.EnableRaisingEvents = true;
            _watchers.Add(built);
        }
    }

    /// <summary>
    /// Publishes the assets folder as a release on <paramref name="channel"/> now and whenever a file in it is saved
    /// (only when something changed), as <c>winche assets deploy</c> would.
    /// </summary>
    private async Task WatchAssetsAsync(string folder, string channel)
    {
        var assets = _app.Services.GetRequiredService<WincheAssets>();
        var name = Path.GetFileName(folder);
        var gate = new SemaphoreSlim(1, 1);
        async Task PublishAsync(bool first)
        {
            await gate.WaitAsync();
            try
            {
                List<AssetsFolder.Entry> local;
                try { local = AssetsFolder.Read(folder); }
                catch (CliException ex) { _out.WriteLine($"{DateTime.Now:HH:mm:ss} ✗ assets: {ex.Message}"); return; }
                if (await assets.ChannelsAsync() is var channels && channels.FirstOrDefault(c => c.Name == channel) is { } current
                    && await assets.ReleaseAsync(current.Release) is { } release
                    && release.Files.Count == local.Count && local.All(e => release.Files.TryGetValue(e.Path, out var f) && f.Hash == e.Hash))
                {
                    if (first) _out.WriteLine($"{DateTime.Now:HH:mm:ss} 📦 assets: {channel} is release #{release.Number} ({local.Count} files)");
                    return;
                }
                var missing = (await assets.MissingAsync([.. local.Select(e => e.Hash)])).ToHashSet();
                foreach (var e in local)
                    if (missing.Remove(e.Hash))
                        await using (var stream = File.OpenRead(e.File)) await assets.PutContentAsync(stream, e.Hash);
                var published = await assets.PublishAsync(new AssetPublishRequest(
                    local.ToDictionary(e => e.Path, e => new AssetFile(e.Hash, e.Size, ""), StringComparer.Ordinal),
                    first ? $"{name}/ at start" : $"{name}/ saved", channel), "emulator");
                _out.WriteLine($"{DateTime.Now:HH:mm:ss} {(first ? "📦" : "↻")} assets: release #{published.Number} on {channel} ({local.Count} files)");
            }
            catch (AssetsException ex)
            {
                _out.WriteLine($"{DateTime.Now:HH:mm:ss} ✗ assets: {ex.Message}");
                foreach (var p in ex.Problems) _out.WriteLine("    " + p);
            }
            catch (IOException) { /* mid-save: the next event publishes */ }
            finally { gate.Release(); }
        }
        await PublishAsync(first: true);
        var watcher = new FileSystemWatcher(folder) { IncludeSubdirectories = true, NotifyFilter = NotifyFilters.LastWrite | NotifyFilters.FileName | NotifyFilters.Size };
        CancellationTokenSource? pending = null;
        var debounce = new object();
        void Changed(object? _, FileSystemEventArgs e)
        {
            if (e.FullPath.Contains($"{Path.DirectorySeparatorChar}.")) return;   // hidden files, editors' temp files
            CancellationTokenSource cts;
            lock (debounce) { pending?.Cancel(); pending = cts = new CancellationTokenSource(); }
            _ = Task.Delay(300, cts.Token).ContinueWith(t => { if (!t.IsCanceled) _ = PublishAsync(first: false); }, TaskScheduler.Default);
        }
        watcher.Changed += Changed;
        watcher.Created += Changed;
        watcher.Deleted += Changed;
        watcher.Renamed += (s, e) => Changed(s, e);
        watcher.EnableRaisingEvents = true;
        _watchers.Add(watcher);
    }

    /// <summary>Re-applies a rules file whenever it's saved; a file with an error leaves the previous rules in force.</summary>
    private void Watch(string? file, string repositoryKey)
    {
        if (file is null) return;
        var repository = _app.Services.GetRequiredKeyedService<IMutableRuleSetRepository>(repositoryKey);
        var name = Path.GetFileName(file);
        var watcher = new FileSystemWatcher(Path.GetDirectoryName(Path.GetFullPath(file))!, name)
        {
            NotifyFilter = NotifyFilters.LastWrite | NotifyFilters.FileName | NotifyFilters.Size | NotifyFilters.CreationTime,
        };
        var gate = new object();
        CancellationTokenSource? pending = null;
        void Changed(object? _, FileSystemEventArgs __)
        {
            CancellationTokenSource cts;
            lock (gate)
            {
                pending?.Cancel();
                pending = cts = new CancellationTokenSource();
            }
            _ = Task.Delay(150, cts.Token).ContinueWith(t =>
            {
                if (t.IsCanceled) return;
                try
                {
                    repository.Update(RuleText.ParseRuleSet(ReadShared(file)));
                    _out.WriteLine($"{DateTime.Now:HH:mm:ss} ↻ {name} reloaded");
                }
                catch (RuleSyntaxException ex)
                {
                    _out.WriteLine($"{DateTime.Now:HH:mm:ss} ✗ {name}:{ex.Line}:{ex.Column}: {ex.Reason} (the previous rules stay in force)");
                }
                catch (IOException)
                {
                    // Mid-save; the next event retries.
                }
            }, TaskScheduler.Default);
        }
        watcher.Changed += Changed;
        watcher.Created += Changed;
        watcher.Renamed += (s, e) => Changed(s, e);
        watcher.EnableRaisingEvents = true;
        _watchers.Add(watcher);
    }

    private static string ReadShared(string file)
    {
        using var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var reader = new StreamReader(stream, Encoding.UTF8);
        return reader.ReadToEnd();
    }

    /// <summary>One line per database and storage request: method, path (documents decoded), status — denials marked.</summary>
    private static Func<HttpContext, RequestDelegate, Task> RequestLog(TextWriter output) => async (ctx, next) =>
    {
        await next(ctx);
        var path = ctx.Request.Path.Value ?? "";
        if (!(path.StartsWith("/documents", StringComparison.Ordinal) || path.StartsWith("/files", StringComparison.Ordinal) || path.StartsWith("/assets", StringComparison.Ordinal))) return;
        var status = ctx.Response.StatusCode;
        var who = WincheCaller.UidOf(await ctx.WincheCallerOf()) is { } uid ? $" as {uid}" : " signed out";
        var shown = Readable(path, "/documents/v1/") ?? Readable(path, "/files/v1/") ?? path;
        var note = status == 403 ? "  ← denied by the rules" : "";
        output.WriteLine($"{DateTime.Now:HH:mm:ss} {ctx.Request.Method,-6} {shown}{who} → {status}{note}");
    };

    /// <summary>"/files/v1/cHVibGlj…:upload" → "/files/v1/public/hello.txt:upload": the base64 path the clients send, decoded.</summary>
    private static string? Readable(string path, string prefix)
    {
        if (!path.StartsWith(prefix, StringComparison.Ordinal)) return null;
        var rest = path[prefix.Length..];
        var colon = rest.IndexOf(':');
        var encoded = colon < 0 ? rest : rest[..colon];
        return Decode(encoded) is { } decoded ? prefix + decoded + (colon < 0 ? "" : rest[colon..]) : null;
    }

    private static string? Decode(string b64)
    {
        try
        {
            var text = WincheBase64Url.Decode(b64);
            return text.Length > 0 && text.All(c => !char.IsControl(c) && c != '\uFFFD') ? text : null;
        }
        catch (FormatException)
        {
            return null;
        }
    }

    /// <summary>Cancelled when the server stops on its own (SIGTERM, for instance), so the CLI stops too.</summary>
    public CancellationToken Stopping =>
        _app.Services.GetRequiredService<Microsoft.Extensions.Hosting.IHostApplicationLifetime>().ApplicationStopping;

    public async ValueTask DisposeAsync()
    {
        foreach (var w in _watchers) w.Dispose();
        using (var stop = new CancellationTokenSource(TimeSpan.FromSeconds(5)))
        {
            try { await _app.StopAsync(stop.Token); } catch (OperationCanceledException) { }
        }
        await _app.DisposeAsync();
        if (_postgres is not null) await _postgres.DisposeAsync();
        if (_tempData is not null)
        {
            try { Directory.Delete(_tempData, recursive: true); } catch (IOException) { }
        }
    }
}

/// <summary>The emulator sends no email: it prints each message's link, to open in a browser.</summary>
internal sealed class EmulatorEmailSender(TextWriter output, string issuer, Func<string> baseUrl) : Winche.Auth.Email.IAuthEmailSender
{
    public Task SendAsync(Winche.Auth.Email.AuthEmailMessage message, CancellationToken ct)
    {
        lock (output)
        {
            output.WriteLine($"{DateTime.Now:HH:mm:ss} ✉ {message.Kind,-14} to {message.To}: \"{message.Subject}\"");
            if (message.Link is not null)
                output.WriteLine($"         {(message.Link.StartsWith(issuer, StringComparison.Ordinal) ? baseUrl() + message.Link[issuer.Length..] : message.Link)}");
        }
        return Task.CompletedTask;
    }
}
