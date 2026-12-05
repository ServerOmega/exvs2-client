using Exvs2.CardServer.Cli;
using Exvs2.CardServer.Core.Config;
using Exvs2.CardServer.Hosting;
using Exvs2.CardServer.Http;

// exvs2-card-server: clean-room EXVS2 IB card server. Headless: no web pages. See README.md and docs/.
//   exvs2-card-server [serve] [--config FILE]      run the server
//   exvs2-card-server init [--config FILE]         write a starter cardserver.json (loopback, placeholders)
//   exvs2-card-server import-config SERVER_JSON [--config FILE]
//   exvs2-card-server import-legacy COPY.db (--server-id N | --old-config server.json) [--apply]   one-time card import
//   exvs2-card-server admin <command> ...          operator CLI (see `admin` with no command)
//   exvs2-card-server capture --listen URL --upstream URL [--out DIR]
//   exvs2-card-server client [--no-browser]       the player Client headless: + web UI on the game port + built-in LM
//   exvs2-card-server release keygen|sign|verify ...  update signing (docs/RELEASES.md)
//   exvs2-card-server version

// [2026-12-04] the update helper: a copy of this program that replaces the files after the Client has closed
if (Exvs2.CardServer.Web.UpdateRestart.IsHelper(args)) return Exvs2.CardServer.Web.UpdateRestart.RunHelper(args);
args = Exvs2.CardServer.Web.UpdateRestart.WaitForOld(args);
string? configPath = null;
var rest = new List<string>();
for (int i = 0; i < args.Length; i++)
{
    if (args[i] == "--config" && i + 1 < args.Length) configPath = args[++i];
    else rest.Add(args[i]);
}
var cmd = rest.Count > 0 ? rest[0] : "serve";
var cmdArgs = rest.Skip(1).ToArray();

switch (cmd)
{
    case "release":
    {
        // Release signing (docs/RELEASES.md). Never run by the app itself; keys stay off the repo.
        //   release keygen --out KEY.pem          new ECDSA P-256 key; prints the public key for UpdateSignature.TrustedKeys
        //   release sign --key KEY.pem SHA256SUMS writes SHA256SUMS.sig next to it
        //   release verify SHA256SUMS [PUBKEY]    checks SHA256SUMS.sig against the built-in (or given) public key
        var sub = cmdArgs.FirstOrDefault();
        string? Opt(string name) { var i = Array.IndexOf(cmdArgs, name); return i >= 0 && i + 1 < cmdArgs.Length ? cmdArgs[i + 1] : null; }
        switch (sub)
        {
            case "keygen":
            {
                var outPath = Opt("--out") ?? throw new ArgumentException("--out KEY.pem is required");
                if (File.Exists(outPath)) { Console.Error.WriteLine($"{outPath} exists; not overwritten."); return 1; }
                var (priv, pub) = Exvs2.CardServer.Local.Update.UpdateSignature.NewKeyPair();
                var o = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write };
                if (!OperatingSystem.IsWindows()) o.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
                using (var f = new FileStream(outPath, o)) using (var w = new StreamWriter(f)) w.Write(priv);
                Console.WriteLine("private key written to " + outPath + " (keep it offline; never commit it)");
                Console.WriteLine("public key: " + pub);
                return 0;
            }
            case "sign":
            {
                var key = Opt("--key") ?? throw new ArgumentException("--key KEY.pem is required");
                var sums = cmdArgs.Last();
                var sig = Exvs2.CardServer.Local.Update.UpdateSignature.Sign(File.ReadAllBytes(sums), File.ReadAllText(key));
                File.WriteAllText(sums + ".sig", sig);
                Console.WriteLine("wrote " + sums + ".sig");
                return 0;
            }
            case "verify":
            {
                var sums = cmdArgs.ElementAtOrDefault(1) ?? throw new ArgumentException("SHA256SUMS path is required");
                var keys = cmdArgs.Length > 2 ? new[] { cmdArgs[2] } : null;
                var ok = Exvs2.CardServer.Local.Update.UpdateSignature.Verify(File.ReadAllBytes(sums), File.ReadAllText(sums + ".sig"), keys);
                Console.WriteLine(ok ? "signature OK" : "signature NOT valid");
                return ok ? 0 : 1;
            }
            default:
                Console.Error.WriteLine("usage: release keygen --out KEY.pem | release sign --key KEY.pem SHA256SUMS | release verify SHA256SUMS [PUBKEY]");
                return 64;
        }
    }

    case "version":
        Console.WriteLine($"exvs2-card-server {ServerContext.Version}");
        return 0;

    case "init":
    {
        var path = Path.GetFullPath(configPath ?? ConfigLoader.FileName);
        if (File.Exists(path)) { Console.Error.WriteLine($"{path} already exists; not overwritten."); return 1; }
        File.WriteAllText(path, ConfigLoader.StarterJson());
        Console.WriteLine($"wrote {path}");
        return 0;
    }

    case "import-config":
    {
        if (cmdArgs.Length < 1) { Console.Error.WriteLine("usage: exvs2-card-server import-config PATH/TO/server.json [--config FILE]"); return 2; }
        try
        {
            var path = Path.GetFullPath(configPath ?? ConfigLoader.FileName);
            var lc = File.Exists(path) ? ConfigLoader.Load(path) : new LoadedConfig(new ServerConfig(), path, Path.GetDirectoryName(path)!);
            var notes = ConfigLoader.ImportLegacy(cmdArgs[0], lc.Config, secret => Exvs2.CardServer.Core.Security.Secrets.SecretFiles.WriteText(lc.InData(lc.Config.Matchmaking.TagSecretFile), secret));
            ConfigLoader.Validate(lc.Config);
            File.WriteAllText(path, System.Text.Json.JsonSerializer.Serialize(lc.Config, ServerConfig.JsonOptions));
            Console.WriteLine($"updated {path}: " + string.Join(", ", notes));
            return 0;
        }
        catch (ConfigException ex) { Console.Error.WriteLine("config: " + ex.Message); return 1; }
    }

    case "import-legacy":
        return LegacyImportCli.Run(cmdArgs, configPath, Console.Out, Console.Error);

    case "admin":
        return await AdminCli.Run(cmdArgs, configPath, Console.Out);

    case "capture":
    {
        string? Opt(string n) { var i = Array.IndexOf(cmdArgs, n); return i >= 0 && i + 1 < cmdArgs.Length ? cmdArgs[i + 1] : null; }
        var listen = Opt("--listen"); var upstream = Opt("--upstream");
        if (listen is null || upstream is null) { Console.Error.WriteLine("usage: exvs2-card-server capture --listen http://0.0.0.0:28101 --upstream http://127.0.0.1:28080 [--out captures]"); return 2; }
        using var cts = new CancellationTokenSource();
        Console.CancelKeyPress += (_, e) => { e.Cancel = true; cts.Cancel(); };
        return await CaptureProxy.Run(listen, upstream, Opt("--out") ?? "captures", cts.Token);
    }

    case "client":
    {
        // The player Client without its window (Linux servers, no display): card server + web UI + built-in LM.
        var lc = configPath is null ? ConfigLoader.LoadOrCreateDefault() : ConfigLoader.LoadOrCreate(configPath);
        var rt = new Exvs2.CardServer.Web.ClientRuntime(lc, headless: true);
        rt.Log.Line += l => Console.WriteLine($"{l.At:HH:mm:ss} {l.Level,-5} [{l.Source}] {l.Text}");
        var restart = false;
        try { await rt.StartAsync(openBrowser: !cmdArgs.Contains("--no-browser")); }
        catch (IOException ex) { Console.Error.WriteLine(ex.Message); return 2; }
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var sigInt = System.Runtime.InteropServices.PosixSignalRegistration.Create(System.Runtime.InteropServices.PosixSignal.SIGINT, c => { c.Cancel = true; done.TrySetResult(); });
        using var sigTerm = System.Runtime.InteropServices.PosixSignalRegistration.Create(System.Runtime.InteropServices.PosixSignal.SIGTERM, c => { c.Cancel = true; done.TrySetResult(); });
        rt.RestartRequested += () => { restart = true; Console.WriteLine("Updating, the Client will restart…"); done.TrySetResult(); };
        await done.Task;
        rt.Log.Info("client", "Stopping…");
        var stop = rt.DisposeAsync().AsTask();
        if (await Task.WhenAny(stop, Task.Delay(10_000)) != stop) { Console.Error.WriteLine("Shutdown took too long; exiting."); return 3; }
        if (restart && Exvs2.CardServer.Local.Update.UpdateApply.ReadPlan(lc.DataDir) is not null) return Exvs2.CardServer.Web.UpdateRestart.HandOff(lc.DataDir, args) ? 0 : 4;
        if (restart) return Exvs2.CardServer.Web.UpdateRestart.Relaunch(args, lc.DataDir) ? 0 : 4;
        return 0;
    }

    case "serve":
    {
        LoadedConfig lc;
        ServerHandle h;
        try
        {
            lc = ConfigLoader.Load(configPath);
            h = ServerHost.Build(lc);
        }
        catch (ConfigException ex) { Console.Error.WriteLine("config: " + ex.Message); return 1; }
        catch (InvalidOperationException ex) { Console.Error.WriteLine("startup: " + ex.Message); return 1; }
        var clashes = PortCheck.FindInUse(lc.Config);
        if (clashes.Count > 0)
        {
            foreach (var cl in clashes) Console.Error.WriteLine("startup: " + PortCheck.Message(cl));
            await h.App.DisposeAsync();
            return 3;
        }
        try { await h.App.StartAsync(); }
        catch (Exception ex) when (PortCheck.IsAddressInUse(ex))
        {
            Console.Error.WriteLine("startup: " + PortCheck.GenericMessage(lc.Config));
            await h.App.DisposeAsync();
            return 3;
        }
        var c = h.Context;
        Console.WriteLine($"exvs2-card-server {ServerContext.Version}");
        Console.WriteLine($"  game  : {c.GameAddress}   (set the cab's Server= to this host and port)");
        Console.WriteLine($"  admin : {c.AdminAddress}  (token file: {Path.Combine(lc.DataDir, TokenFile.FileName)})");
        if (c.OwnerListen is not null) Console.WriteLine($"  owner : {c.OwnerAddress}");
        Console.WriteLine($"  data  : {lc.DataDir}");
        Console.WriteLine($"  matchmaker: {lc.Config.Matchmaking.Label} (match url {(lc.Config.Matchmaking.MatchUrl.Length > 0 ? "set" : "not set")}, room registry {(c.Rooms.Configured ? "on" : "off")}, tag secret {(c.TagSecretSet ? "set" : "not set")})");
        Console.Out.Flush();
        await h.App.WaitForShutdownAsync();
        return 0;
    }

    default:
        Console.Error.WriteLine($"unknown command '{cmd}'. Commands: serve, init, import-config, import-legacy, admin, capture, client, release, version");
        return 2;
}
