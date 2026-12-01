using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json.Nodes;
using Winche.Cli.Emulator;
using Xunit;

namespace Winche.Cli.Tests;

/// <summary><c>winche emulators</c>: the database, storage and console in-process, on the test Postgres.</summary>
[Collection("postgres")]
public sealed class EmulatorTests(PostgresFixture fx) : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("winche-emulator-").FullName;

    public void Dispose() => Directory.Delete(_dir, recursive: true);

    private string File(string name, string text)
    {
        var path = Path.Combine(_dir, name);
        System.IO.File.WriteAllText(path, text);
        return path;
    }

    private Task<EmulatorHost> Start(TextWriter log, string? databaseRules = null, string? storageRules = null, string integrity = "monitor", string? realtimeRules = null) =>
        EmulatorHost.StartAsync(new EmulatorOptions
        {
            Port = 0,
            ConnectionString = fx.ConnectionString,
            DataDirectory = Path.Combine(_dir, "data"),
            DatabaseRules = databaseRules,
            StorageRules = storageRules,
            RealtimeRules = realtimeRules,
            Integrity = integrity,
        }, log, default);

    private static HttpClient As(EmulatorHost host, string? uid, params (string, object?)[] claims)
    {
        var client = new HttpClient { BaseAddress = new Uri(host.BaseUrl) };
        if (uid is not null)
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer",
                TestTokens.Mint(uid, claims.ToDictionary(c => c.Item1, c => c.Item2)));
        return client;
    }

    private static string Doc(string path) => "/documents/v1/" + Convert.ToBase64String(Encoding.UTF8.GetBytes(path));
    private static string FilePath(string path) => "/files/v1/" + Convert.ToBase64String(Encoding.UTF8.GetBytes(path)).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    private static Task<HttpResponseMessage> Put(HttpClient c, string path, string name) =>
        c.PutAsync(Doc(path), JsonContent.Create(new { fields = new { name = new { stringValue = name } } }));

    private static async Task Eventually(Func<Task<bool>> condition)
    {
        for (var i = 0; i < 50; i++)
        {
            if (await condition()) return;
            await Task.Delay(100);
        }
        Assert.Fail("condition not met within 5 s");
    }

    [Fact]
    public async Task Integrity_takes_any_proof_and_when_enforced_refuses_requests_without_a_token()
    {
        var rules = File("database.rules", "match notes/{id} {\n  allow read, write: if true;\n}\n");
        var log = new StringWriter();
        await using var host = await Start(log, databaseRules: rules, integrity: "enforce");
        host.PrintBanner(rules, null);
        Assert.Contains("Integrity         enforced", log.ToString());
        Assert.Equal(HttpStatusCode.Forbidden, (await new HttpClient().GetAsync(host.BaseUrl.TrimEnd('/') + "/realtime/v1/ws")).StatusCode);   // Realtime too
        using var client = As(host, "u1");

        var refused = await Put(client, "notes/a", "x");
        Assert.Equal(HttpStatusCode.Forbidden, refused.StatusCode);
        Assert.Contains("integrity-required", await refused.Content.ReadAsStringAsync());

        // A challenge, then any proof: a token, logged.
        var challenge = await client.PostAsJsonAsync("/integrity/v1/challenge", new { app = "clinic-app" });
        Assert.Equal(HttpStatusCode.OK, challenge.StatusCode);
        var exchanged = await (await client.PostAsJsonAsync("/integrity/v1/exchange", new { app = "clinic-app", provider = "debug", debugToken = "wdt_anything" })).Content.ReadFromJsonAsync<JsonObject>();
        var token = exchanged!["token"]!.GetValue<string>();
        Assert.Contains("Integrity: clinic-app proved itself (debug", log.ToString());
        Assert.Equal(HttpStatusCode.BadRequest, (await client.PostAsJsonAsync("/integrity/v1/exchange", new { app = "clinic-app" })).StatusCode);

        var request = new HttpRequestMessage(HttpMethod.Put, Doc("notes/a")) { Content = JsonContent.Create(new { fields = new { name = new { stringValue = "x" } } }) };
        request.Headers.Add("X-Winche-Integrity", token);
        Assert.Equal(HttpStatusCode.OK, (await client.SendAsync(request)).StatusCode);
        // As on a server: links from emails never need one; a made-up token doesn't pass.
        Assert.NotEqual(HttpStatusCode.Forbidden, (await client.GetAsync("/auth/v1/action?mode=verifyEmail&code=x")).StatusCode);
        var forged = new HttpRequestMessage(HttpMethod.Get, Doc("notes/a"));
        forged.Headers.Add("X-Winche-Integrity", "emu1.made-up");
        Assert.Equal(HttpStatusCode.Forbidden, (await client.SendAsync(forged)).StatusCode);
        // Writes and queries (the database's colon verbs) are enforced like the rest of it.
        var commit = await client.PostAsJsonAsync("/documents/v1:commit", new { writes = Array.Empty<object>() });
        Assert.Equal(HttpStatusCode.Forbidden, commit.StatusCode);
        Assert.Contains("integrity-required", await commit.Content.ReadAsStringAsync());
    }

    [Theory]
    [InlineData("/auth/v1/photos/abc", "GET", true)]
    [InlineData("/auth/v1/photos/abc", "POST", false)]
    [InlineData("/files/v1/signed/x", "GET", true)]
    [InlineData("/auth/v1/providers/staff/changed", "POST", true)]
    [InlineData("/auth/v1/providers/staff/x/changed", "POST", false)]
    public void The_emulator_exempts_what_a_server_does(string path, string method, bool exempt) =>
        Assert.Equal(exempt, Winche.Cli.Emulator.EmulatorIntegrity.Exempt(new Microsoft.AspNetCore.Http.PathString(path), method));

    [Fact]
    public async Task Functions_email_is_kept_in_the_emulators_outbox_and_never_sent()
    {
        var log = new StringWriter();
        await using var host = await Start(log);
        var outbox = host.Email;
        var id = await outbox.SendAsync(new Winche.Functions.FunctionEmailMessage(["ann@example.com"], "Your report", "Hi", "<p>Hi</p>", "team@example.com", "Clinic"), default);
        Assert.False(string.IsNullOrEmpty(id));
        Assert.Contains("ann@example.com", log.ToString());
        Assert.Contains("Your report", log.ToString());

        using var client = As(host, null);
        var listed = JsonNode.Parse(await client.GetStringAsync("/emulator/v1/emails"))!["emails"]!.AsArray();
        var one = Assert.Single(listed)!;
        Assert.Equal(("ann@example.com", "Your report", "<p>Hi</p>", "Clinic"),
            (one["to"]![0]!.GetValue<string>(), one["subject"]!.GetValue<string>(), one["html"]!.GetValue<string>(), one["fromName"]!.GetValue<string>()));
        Assert.Equal(HttpStatusCode.NoContent, (await client.DeleteAsync("/emulator/v1/emails")).StatusCode);
        Assert.Empty(JsonNode.Parse(await client.GetStringAsync("/emulator/v1/emails"))!["emails"]!.AsArray());
    }

    [Fact]
    public async Task Rules_from_the_file_guard_requests_and_reload_on_save()
    {
        var rules = File("database.rules", "match users/{uid} {\n  allow read, write: if request.auth.uid == uid;\n}\n");
        var log = new StringWriter();
        await using var host = await Start(log, databaseRules: rules);
        using var u1 = As(host, "u1");
        using var u2 = As(host, "u2");
        using var anon = As(host, null);

        Assert.Equal(HttpStatusCode.OK, (await Put(u1, "users/u1", "Ann")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await u2.GetAsync(Doc("users/u1"))).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await anon.GetAsync(Doc("users/u1"))).StatusCode);
        var doc = await u1.GetFromJsonAsync<JsonObject>(Doc("users/u1"));
        Assert.Equal("Ann", doc!["fields"]!["name"]!["stringValue"]!.GetValue<string>());

        // Saving the file applies it straight away…
        File("database.rules", "match users/{uid} {\n  allow read: if request.auth != null;\n  allow write: if request.auth.uid == uid;\n}\n");
        await Eventually(async () => (await u2.GetAsync(Doc("users/u1"))).StatusCode == HttpStatusCode.OK);
        Assert.Contains("↻ database.rules reloaded", log.ToString());

        // …and a file with an error leaves the previous rules in force.
        File("database.rules", "match users/{uid} {\n  allow read: if request.auth ==;\n}\n");
        await Eventually(() => Task.FromResult(log.ToString().Contains("✗ database.rules:2:")));
        Assert.Equal(HttpStatusCode.OK, (await u2.GetAsync(Doc("users/u1"))).StatusCode);
        Assert.Contains("the previous rules stay in force", log.ToString());

        // Requests are logged with who made them and what happened.
        Assert.Contains("GET    /documents/v1/users/u1 as u2 → 403  ← denied by the rules", log.ToString());
        Assert.Contains("PUT    /documents/v1/users/u1 as u1 → 200", log.ToString());
    }

    [Fact]
    public async Task Users_sign_up_with_Winche_Auth_and_the_rules_see_them()
    {
        var rules = File("database.rules", "match users/{uid} {\n  allow read, write: if request.auth.uid == uid;\n}\n");
        var log = new StringWriter();
        await using var host = await Start(log, databaseRules: rules);
        using var client = new HttpClient { BaseAddress = new Uri(host.BaseUrl) };

        var signUp = await client.PostAsJsonAsync("/auth/v1/signUp", new { email = "ann@example.com", password = "secret1" });
        Assert.True(signUp.IsSuccessStatusCode, await signUp.Content.ReadAsStringAsync());
        var body = await signUp.Content.ReadFromJsonAsync<JsonObject>();
        var uid = body!["user"]!["uid"]!.GetValue<string>();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", body["accessToken"]!.GetValue<string>());
        Assert.Equal(HttpStatusCode.OK, (await Put(client, $"users/{uid}", "Ann")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await Put(client, "users/u1", "Ann")).StatusCode);

        // Hand-made test tokens still work beside them.
        using var u1 = As(host, "u1");
        Assert.Equal(HttpStatusCode.OK, (await Put(u1, "users/u1", "U1")).StatusCode);

        var guest = await client.PostAsync("/auth/v1/signIn/anonymous", null);
        Assert.True(guest.IsSuccessStatusCode);

        // Google / Apple sign-in with fake ID tokens: the same address is the same user.
        using var anon2 = new HttpClient { BaseAddress = new Uri(host.BaseUrl) };
        var google = await anon2.PostAsJsonAsync("/auth/v1/signIn/idp", new { provider = "google", idToken = TestTokens.MintIdToken("google", "bob@example.com") });
        Assert.True(google.IsSuccessStatusCode, await google.Content.ReadAsStringAsync());
        var bob = (await google.Content.ReadFromJsonAsync<JsonObject>())!["user"]!["uid"]!.GetValue<string>();
        var again = await anon2.PostAsJsonAsync("/auth/v1/signIn/idp", new { provider = "google", idToken = TestTokens.MintIdToken("google", "bob@example.com") });
        Assert.Equal(bob, (await again.Content.ReadFromJsonAsync<JsonObject>())!["user"]!["uid"]!.GetValue<string>());

        // Emails aren't sent: their links are printed, and work.
        var printed = System.Text.RegularExpressions.Regex.Match(log.ToString(), @"✉ verifyEmail\s+to ann@example.com.*\n\s+(http\S+)");
        Assert.True(printed.Success, log.ToString());
        // The link carries its code after '#'; the page a browser opens posts it to show the button.
        var link = new Uri(printed.Groups[1].Value);
        var code = System.Web.HttpUtility.ParseQueryString(link.Fragment.TrimStart('#'))["code"]!;
        using var http = new HttpClient();
        var page = await (await http.PostAsync(new Uri(link, link.AbsolutePath), new FormUrlEncodedContent(new Dictionary<string, string> { ["open"] = "1", ["code"] = code })))
            .Content.ReadAsStringAsync();
        Assert.Contains("Verify my email", page);
    }

    [Fact]
    public async Task Files_upload_and_download_through_the_local_store()
    {
        var rules = File("storage.rules", "match uploads/{uid}/{file=**} {\n  allow read, write: if request.auth.uid == uid;\n}\n");
        await using var host = await Start(TextWriter.Null, storageRules: rules);
        using var u1 = As(host, "u1");
        using var u2 = As(host, "u2");
        var path = FilePath("uploads/u1/notes/a.txt");

        var created = await u1.PutAsJsonAsync(path, new { mimeType = "text/plain", sizeBytes = 5 });
        Assert.Equal(HttpStatusCode.OK, created.StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await u2.PutAsJsonAsync(FilePath("uploads/u1/x.txt"), new { mimeType = "text/plain", sizeBytes = 1 })).StatusCode);

        var upload = await (await u1.PostAsync(path + ":upload", null)).Content.ReadFromJsonAsync<JsonObject>();
        var uploadUrl = upload!["url"]!.GetValue<string>();
        Assert.Matches($"^{System.Text.RegularExpressions.Regex.Escape(host.BaseUrl)}/files/v1/signed/o/uploads/u1/notes/[0-9a-f]{{16}}/a.txt\\?exp=", uploadUrl);   // signed, to the upload's own key
        using (var raw = new HttpClient())
            Assert.Equal(HttpStatusCode.OK, (await raw.PutAsync(uploadUrl, new StringContent("hello"))).StatusCode);

        Assert.Equal(HttpStatusCode.OK, (await u1.PostAsync(path + ":confirm", null)).StatusCode);
        var download = await (await u1.PostAsync(path + ":download", null)).Content.ReadFromJsonAsync<JsonObject>();
        using (var raw = new HttpClient())
            Assert.Equal("hello", await raw.GetStringAsync(download!["url"]!.GetValue<string>()));
        Assert.Single(Directory.GetFiles(Path.Combine(_dir, "data", "storage", "objects", "uploads", "u1", "notes"), "a.txt", SearchOption.AllDirectories));
    }

    [Fact]
    public async Task Exec_runs_a_command_against_the_emulators_and_returns_its_exit_code()
    {
        File("winche.json", """{ "rules": { "database": "database.rules" } }""");
        File("database.rules", "match users/{uid} { allow read; }");
        var stdout = new StringWriter();
        var stderr = new StringWriter();
        var exit = await CliApp.RunAsync(
            ["emulators", "exec", "--port", "0", "--pg", fx.ConnectionString, "--data", Path.Combine(_dir, "data"),
             "curl -sf \"$WINCHE_DATABASE_URL/ping\" > /dev/null && test \"$WINCHE_STORAGE_URL\" = \"$WINCHE_EMULATOR/files/v1\" && exit 7"],
            new CliEnvironment
            {
                Out = stdout, Error = stderr, WorkingDirectory = _dir, ConfigDirectory = _dir,
                GetVariable = _ => null, Http = new HttpClientHandler(), OpenBrowser = _ => { },
            });
        Assert.True(exit == 7, stdout + "\n" + stderr);
        Assert.Contains("exited with 7; stopping the emulators", stdout.ToString());
    }

    [Fact]
    public async Task Configure_writes_winche_options_dart_from_the_emulators_setup()
    {
        await using var host = await EmulatorHost.StartAsync(new EmulatorOptions
        {
            Port = 0, ConnectionString = fx.ConnectionString, DataDirectory = Path.Combine(_dir, "data"), ProjectId = "clinic",
        }, TextWriter.Null, default);
        Directory.CreateDirectory(Path.Combine(_dir, "android"));   // a Flutter app with two platforms
        Directory.CreateDirectory(Path.Combine(_dir, "ios"));
        File("pubspec.yaml", "name: clinic\n");
        var stdout = new StringWriter();
        var stderr = new StringWriter();
        var exit = await CliApp.RunAsync(["configure", "--url", host.BaseUrl],
            new CliEnvironment
            {
                Out = stdout, Error = stderr, WorkingDirectory = _dir, ConfigDirectory = _dir,
                GetVariable = _ => null, Http = new HttpClientHandler(), OpenBrowser = _ => { },
            });
        Assert.True(exit == 0, stdout + "\n" + stderr);
        var dart = System.IO.File.ReadAllText(Path.Combine(_dir, "lib", "winche_options.dart"));
        Assert.Contains("static final android = WincheOptions(", dart);
        Assert.Contains("static final ios = WincheOptions(", dart);
        Assert.DoesNotContain("static final web", dart);
        Assert.Contains("projectId: 'clinic',", dart);
        Assert.Contains($"baseUrl: Uri.parse('{host.BaseUrl.TrimEnd('/')}'),", dart);
        Assert.Contains("services:  database, storage, auth, functions", stdout.ToString());
        Assert.Contains("No app id: register the app (`winche apps:create <name>`", dart);
        Assert.Contains("app:       none", stdout.ToString());

        // The emulators keep no list of apps: an app id is written as given.
        var withApp = await CliApp.RunAsync(["configure", "--url", host.BaseUrl, "--app", "clinic-ios"],
            new CliEnvironment
            {
                Out = stdout, Error = stderr, WorkingDirectory = _dir, ConfigDirectory = _dir,
                GetVariable = _ => null, Http = new HttpClientHandler(), OpenBrowser = _ => { },
            });
        Assert.Equal(0, withApp);
        Assert.Contains("appId: 'clinic-ios',", System.IO.File.ReadAllText(Path.Combine(_dir, "lib", "winche_options.dart")));

        var unreachable = await CliApp.RunAsync(["configure", "--url", "http://127.0.0.1:1"],
            new CliEnvironment
            {
                Out = stdout, Error = stderr, WorkingDirectory = _dir, ConfigDirectory = _dir,
                GetVariable = _ => null, Http = new HttpClientHandler(), OpenBrowser = _ => { },
            });
        Assert.NotEqual(0, unreachable);
        Assert.Contains("Couldn't reach http://127.0.0.1:1", stderr.ToString());
    }

    [Fact]
    public void Tokens_carry_uid_and_claims()
    {
        var claims = TestTokens.Decode(TestTokens.Mint("u1", new Dictionary<string, object?> { ["role"] = "admin", ["level"] = 3L }))!;
        Assert.Equal("u1", claims["uid"]);
        Assert.Equal("u1", claims["sub"]);
        Assert.Equal("admin", claims["role"]);
        Assert.Equal("Int64", claims["level"]!.GetType().Name);
        Assert.Equal(3L, (long)claims["level"]!);
        Assert.Equal("k", TestTokens.Decode("x." + Convert.ToBase64String("{\"sub\":\"k\"}"u8.ToArray()).TrimEnd('=') + ".")!["uid"]);
        Assert.Null(TestTokens.Decode("garbage"));
    }

    [Fact]
    public async Task Realtime_lists_work_on_the_emulator_with_their_rules_file()
    {
        var rules = File("realtime.rules", "match sessions/{s} { allow get: if request.auth != null; allow create: if request.resource.device == request.auth.uid; }\n");
        await using var host = await Start(TextWriter.Null, realtimeRules: rules);
        using var socket = new System.Net.WebSockets.ClientWebSocket();
        var url = host.BaseUrl.Replace("http", "ws").TrimEnd('/') + "/realtime/v1/ws?access_token=" + Uri.EscapeDataString(TestTokens.Mint("ann", new Dictionary<string, object?>()));
        await socket.ConnectAsync(new Uri(url), default);
        async Task<System.Text.Json.Nodes.JsonObject> Next()
        {
            var buffer = new byte[1 << 16];
            var r = await socket.ReceiveAsync(buffer, new CancellationTokenSource(TimeSpan.FromSeconds(10)).Token);
            return System.Text.Json.Nodes.JsonNode.Parse(buffer.AsSpan(0, r.Count))!.AsObject();
        }
        Assert.Equal("welcome", (string?)(await Next())["type"]);
        async Task<System.Text.Json.Nodes.JsonObject> Send(string key)
        {
            var frame = $"{{\"type\":\"append\",\"id\":\"{key}\",\"path\":\"sessions/s1\",\"items\":[{{\"key\":\"{key}\",\"payload\":\"AQ==\"}}]}}";
            await socket.SendAsync(Encoding.UTF8.GetBytes(frame), System.Net.WebSockets.WebSocketMessageType.Text, true, default);
            return await Next();
        }
        Assert.Equal(1L, (long)(await Send("ann:1"))["result"]!["positions"]![0]!);
        Assert.Equal("permission-denied", (string?)(await Send("bob:1"))["error"]!["code"]);   // the rules file decides
        Assert.Contains("/realtime/v1/ws", await new HttpClient().GetStringAsync(host.BaseUrl.TrimEnd('/') + "/.well-known/winche"));
    }
}
