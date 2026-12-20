using System;
using System.Linq;
using System.Reflection;
using System.Runtime.Versioning;
using Xunit;

namespace Panoptid.Argus.Tests;

public sealed class PackageTests
{
    private static readonly Assembly Core = typeof(ArgusClient).Assembly;

    /// <summary>The User-Agent header and the doctor print the constant.</summary>
    [Fact]
    public void The_version_constant_matches_the_package_version()
    {
        var informational = Core.GetCustomAttribute<AssemblyInformationalVersionAttribute>()!.InformationalVersion;
        Assert.Equal(ArgusSdk.Version, informational.Split('+')[0]);
        Assert.Equal("argus-dotnet/" + ArgusSdk.Version, ArgusSdk.UserAgent);
    }

    [Fact]
    public void The_intended_build_is_tested()
    {
        var framework = Core.GetCustomAttribute<TargetFrameworkAttribute>()!.FrameworkName;
#if TEST_NETSTANDARD
        Assert.Equal(".NETStandard,Version=v2.0", framework);
        Assert.Contains(Core.GetReferencedAssemblies(), a => a.Name == "netstandard");
#else
        Assert.Equal(".NETCoreApp,Version=v8.0", framework);
        // No third-party code, and nothing to download.
        Assert.All(Core.GetReferencedAssemblies(), a => Assert.StartsWith("System.", a.Name, StringComparison.Ordinal));
#endif
    }

    [Fact]
    public void Implementation_details_are_internal()
    {
        Assert.All(Core.GetExportedTypes(), type => Assert.Equal("Panoptid.Argus", type.Namespace));
        // Adding a name here is a deliberate decision: it cannot be taken back in version 1.
        Assert.Equal(
            new[]
            {
                "ArgusAttestation", "ArgusChannel", "ArgusClient", "ArgusClientDependencies", "ArgusClientOptions",
                "ArgusConfigurationException", "ArgusDecision", "ArgusEnrichment", "ArgusException", "ArgusFieldError", "ArgusHealth",
                "ArgusHttpHandler", "ArgusLogLevel", "ArgusMatchedRule", "ArgusProblem", "ArgusReasons", "ArgusSdk", "ArgusShadow",
                "ArgusVerdict", "AttestationProvider", "AttestationStatus", "CircuitBreakerOutcome", "CircuitBreakerOutcomeKind",
                "CircuitBreakerPermit", "CircuitBreakerState", "DefaultPhoneNormalizer", "EntityHasher", "EvaluateEventType",
                "EvaluateRequest", "EventResult", "IArgusClient", "IArgusLogger", "ICircuitBreaker", "ICircuitBreakerStore",
                "IPhoneNormalizer", "LookupCity", "LookupContinent", "LookupCountry", "LookupLocation", "LookupNetwork", "LookupOptions",
                "LookupPostal", "LookupResult", "LookupSubdivision", "NetIntel", "NetIntelGeo", "NetIntelNetType", "NetIntelNetwork",
                "OutcomeEvent", "OutcomeType", "PhoneNumbers",
            },
            Core.GetExportedTypes().Select(type => type.Name).OrderBy(name => name, StringComparer.Ordinal));
    }
}
