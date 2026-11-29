using System.Net;
using Dekaf.Networking;

namespace Dekaf.Tests.Unit.Networking;

public sealed class DnsPreferenceLifetimeTests
{
    private static readonly IPAddress s_first = IPAddress.Parse("192.0.2.10");
    private static readonly IPAddress s_second = IPAddress.Parse("192.0.2.11");

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task HostnameChurn_RetainsAtMost1024Preferences(bool concurrent)
    {
        var resolver = new ClientDnsEndpointResolver(new Lookup());
        string[] hosts = Enumerable.Range(0, 4096).Select(index => $"broker-{index}.example").ToArray();
        if (concurrent)
        {
            Parallel.For(0, hosts.Length, index => resolver.MarkSuccessful(hosts[index], 9092, ClientDnsLookup.UseAllDnsIps, s_second));
        }
        else
        {
            foreach (string host in hosts)
            {
                resolver.MarkSuccessful(host, 9092, ClientDnsLookup.UseAllDnsIps, s_second);
            }
        }

        // Count externally observable preferences, independent of cache representation/hash collisions.
        int retained = 0;
        foreach (string host in hosts)
        {
            IReadOnlyList<ClientDnsEndpoint> endpoints = await resolver.ResolveAsync(host, 9092, ClientDnsLookup.UseAllDnsIps, default);
            if (endpoints[0].Address.Equals(s_second))
            {
                retained++;
            }
        }

        await Assert.That(retained).IsGreaterThan(0);
        await Assert.That(retained).IsLessThanOrEqualTo(1024);

        resolver.MarkSuccessful("most-recent.example", 9092, ClientDnsLookup.UseAllDnsIps, s_second);
        IReadOnlyList<ClientDnsEndpoint> latest = await resolver.ResolveAsync("most-recent.example", 9092, ClientDnsLookup.UseAllDnsIps, default);
        await Assert.That(latest[0].Address).IsEqualTo(s_second);
    }

    [Test]
    public async Task DuplicateAddresses_PreserveDnsOrderAndUniqueEndpoints()
    {
        var lookup = new Lookup { Addresses = [s_first, IPAddress.Parse("192.0.2.10"), s_second, s_second] };
        var resolver = new ClientDnsEndpointResolver(lookup);
        IReadOnlyList<ClientDnsEndpoint> endpoints = await resolver.ResolveAsync("duplicates.example", 9092, ClientDnsLookup.UseAllDnsIps, default);
        await Assert.That(endpoints.Count).IsEqualTo(2);
        await Assert.That(endpoints[0].Address).IsEqualTo(s_first);
        await Assert.That(endpoints[1].Address).IsEqualTo(s_second);

        resolver.MarkSuccessful("duplicates.example", 9092, ClientDnsLookup.UseAllDnsIps, s_second);
        endpoints = await resolver.ResolveAsync("duplicates.example", 9092, ClientDnsLookup.UseAllDnsIps, default);
        await Assert.That(endpoints.Count).IsEqualTo(2);
        await Assert.That(endpoints[0].Address).IsEqualTo(s_second);
        await Assert.That(endpoints[1].Address).IsEqualTo(s_first);
    }

    [Test]
    public async Task RepeatedSuccess_UpdatesExistingPreference()
    {
        var resolver = new ClientDnsEndpointResolver(new Lookup());
        for (int index = 0; index < 10000; index++)
        {
            resolver.MarkSuccessful("stable.example", 9092, ClientDnsLookup.UseAllDnsIps, index % 2 == 0 ? s_first : s_second);
        }

        IReadOnlyList<ClientDnsEndpoint> endpoints = await resolver.ResolveAsync("stable.example", 9092, ClientDnsLookup.UseAllDnsIps, default);
        await Assert.That(endpoints[0].Address).IsEqualTo(s_second);
    }

    [Test]
    public async Task Preference_OnlyAppliesToCurrentDnsResultAndMatchingEndpoint()
    {
        var lookup = new Lookup();
        var resolver = new ClientDnsEndpointResolver(lookup);
        resolver.MarkSuccessful("alias.example", 9092, ClientDnsLookup.UseAllDnsIps, s_second);
        IReadOnlyList<ClientDnsEndpoint> otherPort = await resolver.ResolveAsync("alias.example", 9093, ClientDnsLookup.UseAllDnsIps, default);
        IReadOnlyList<ClientDnsEndpoint> canonical = await resolver.ResolveAsync("alias.example", 9092, ClientDnsLookup.ResolveCanonicalBootstrapServersOnly, default);
        await Assert.That(otherPort[0].Address).IsEqualTo(s_first);
        await Assert.That(canonical[0].Address).IsEqualTo(s_first);
        await Assert.That(canonical[0].TargetHost).IsEqualTo("canonical.example");

        lookup.Addresses = [s_first];
        IReadOnlyList<ClientDnsEndpoint> changed = await resolver.ResolveAsync("alias.example", 9092, ClientDnsLookup.UseAllDnsIps, default);
        await Assert.That(changed.Count).IsEqualTo(1);
        await Assert.That(changed[0].Address).IsEqualTo(s_first);
    }

    private sealed class Lookup : IDnsLookup
    {
        internal IPAddress[] Addresses
        {
            get; set;
        } = [s_first, s_second];
        public ValueTask<IPAddress[]> GetHostAddressesAsync(string host, CancellationToken cancellationToken)
        {
            return ValueTask.FromResult(Addresses);
        }
        public ValueTask<IPHostEntry> GetHostEntryAsync(string host, CancellationToken cancellationToken)
        {
            return ValueTask.FromResult(new IPHostEntry { HostName = "canonical.example", AddressList = Addresses });
        }
    }
}
