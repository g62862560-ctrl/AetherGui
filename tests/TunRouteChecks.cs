using AetherGui;

static class TunRouteChecks
{
    internal static void Run()
    {
        var ethernet = Guid.NewGuid();
        const string prefix = "104.16.0.0/13";
        var added = new TunMode.OwnedRoute(ethernet, prefix, "192.168.1.1", 100_000, 100_100, 3, 0);
        Check(!(added with { ObservedOrigin = null }).Matches(1, 3, 0, 10, 110_500),
            "An unconfirmed add is not eligible for recovery");
        Check(added.Matches(1, 3, 0, 10, 110_500), "Original static route is eligible for recovery");
        Check(!added.Matches(1, 3, 0, 100, 110_500), "Older pre-existing route is never eligible for recovery");
        Check(!added.Matches(1, 3, 0, 0, 110_500), "Newer replacement route is not removed");
        Check(!added.Matches(2, 3, 0, 10, 110_500), "A changed route metric is not removed");
        Check(!added.Matches(1, 3, 2, 10, 110_500), "A DHCP route is not removed");
        Check(!(added with { Prefix = "0.0.0.0/0" }).IsValid, "Journal cannot authorize a legacy default delete");
        Check(!(added with { Gateway = "0.0.0.0" }).IsValid, "Journal cannot turn a bypass into an on-link route");
        Check(!(added with { Prefix = "0.0.0.0/1" }).IsValid, "TUN routes must be on-link");

        static void Check(bool condition, string name)
        {
            if (!condition) throw new Exception(name);
            Console.WriteLine("PASS: " + name);
        }
    }
}
