using Exvs2.CardServer.AdminProto.Http;

// exvs2-admin-proto: the admin API prototype (docs/ADMIN-API.md) with an in-memory store.
//   exvs2-admin-proto [--data-dir DIR] [--admin-url http://127.0.0.1:28085] [--owner-url http://127.0.0.1:28086] [--demo]
// Prints the two listen addresses once ready (port 0 picks a free port) and the token file path, never the token.

string dataDir = Path.Combine(AppContext.BaseDirectory, "data");
string adminUrl = "http://127.0.0.1:28085";
string ownerUrl = "http://127.0.0.1:28086";
bool demo = false;
for (int i = 0; i < args.Length; i++)
{
    switch (args[i])
    {
        case "--data-dir" when i + 1 < args.Length: dataDir = Path.GetFullPath(args[++i]); break;
        case "--admin-url" when i + 1 < args.Length: adminUrl = args[++i]; break;
        case "--owner-url" when i + 1 < args.Length: ownerUrl = args[++i]; break;
        case "--demo": demo = true; break;
        default:
            Console.Error.WriteLine("usage: exvs2-admin-proto [--data-dir DIR] [--admin-url http://127.0.0.1:PORT] [--owner-url http://IP:PORT] [--demo]");
            return 2;
    }
}

AdminHostHandle h;
try { h = AdminHost.Build(new AdminHostOptions(dataDir, adminUrl, demo, ownerUrl)); }
catch (InvalidOperationException ex) { Console.Error.WriteLine("admin-api: " + ex.Message); return 1; }

await h.App.StartAsync();
Console.WriteLine($"admin-api: listening on {h.AdminAddress}");
Console.WriteLine($"owner-api: listening on {h.OwnerAddress}");
Console.WriteLine($"admin-api: token file {Path.Combine(dataDir, TokenFile.FileName)}");
if (demo) Console.WriteLine("admin-api: demo data loaded (fake cards only)");
if (!LoopbackRules.IsLoopbackHost(new Uri(ownerUrl).Host))
    Console.WriteLine("owner-api: listening beyond this PC over plain http: requests are signed, but put TLS in front so players' data is private.");
Console.Out.Flush();
await h.App.WaitForShutdownAsync();
return 0;
