using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Text.RegularExpressions;
using Xunit;

namespace Panoptid.Argus.Tests;

/// <summary>
/// Keeps private details out of this public repository. The tests are allowlists on purpose: naming
/// forbidden values here would publish them.
/// </summary>
/// <remarks>
/// They check the files git tracks or would track, new ones included, so that ignored build output never
/// fails them; local notes and editor settings are skipped even when no .gitignore names them. Outside a
/// git checkout, such as an extracted source archive, they walk the tree instead.
/// </remarks>
public sealed class RepositoryHygieneTests
{
    private static readonly string[] SkippedDirectories =
    {
        ".git", ".idea", ".obsidian", ".vs", ".vscode", "artifacts", "bin", "obj", "TestResults",
    };

    /// <summary>Hosts that documentation may link to, besides the names reserved by RFC 2606.</summary>
    private static readonly HashSet<string> PublicHosts = new(StringComparer.OrdinalIgnoreCase)
    {
        "api.nuget.org", "api.panoptid.online", "github.com", "img.shields.io", "keepachangelog.com", "learn.microsoft.com", "panoptid.online", "semver.org", "www.nuget.org",
    };

    private static readonly Regex ReservedHost = new(@"(^|\.)(example(\.com|\.net|\.org)?|test|invalid|localhost)$", RegexOptions.IgnoreCase);

    private static readonly Regex IPv4 = new(@"(?<![\w.])(?:[0-9]{1,3}\.){3}[0-9]{1,3}(?![\w.]?[0-9])");
    private static readonly Regex IPv6 = new(@"(?<![\w:.])[0-9A-Fa-f]{0,4}(?::[0-9A-Fa-f]{0,4}){2,7}(?![\w:]|\.[0-9])");
    private static readonly Regex Link = new("\\b(?:https?|ftp)://[^\\s\"'<>)`\\\\{}]+", RegexOptions.IgnoreCase);
    private static readonly Regex Email = new(@"[A-Za-z0-9._%+-]+@((?:[A-Za-z0-9-]+\.)+[A-Za-z]{2,})\b");

    private static readonly Dictionary<string, Regex> Forbidden = new()
    {
        ["a private path"] = new(@"(?<![\w.])/(?:root|home|Users)/"),
        ["a private Windows path"] = new(@"\b[A-Za-z]:\\{1,2}Users\\", RegexOptions.IgnoreCase),
        ["a private key"] = new("-----BEGIN [A-Z ]*PRIVATE"),
        ["an API key"] = new("argus_live_[A-Za-z0-9]", RegexOptions.IgnoreCase),
    };

    private static readonly string Root = FindRoot();

    [Fact]
    public void Only_documentation_addresses_hosts_and_paths_are_used()
    {
        var problems = new List<string>();
        var scanned = 0;
        foreach (var path in (IEnumerable<string>?)TrackedFiles(Root) ?? Files(Root))
        {
            var text = File.ReadAllText(path);
            if (text.Contains('\0'))
            {
                continue; // binary
            }
            scanned++;
            problems.AddRange(Check(text).Select(problem => $"{Path.GetRelativePath(Root, path)} contains {problem}"));
        }
        Assert.True(problems.Count == 0, string.Join(Environment.NewLine, problems));
        Assert.True(scanned > 50, $"only {scanned} files were scanned");
    }

    /// <summary>The scanner itself works. The samples are put together here, so that it does not find them.</summary>
    [Theory]
    [InlineData("/", "home/someone/project")]
    [InlineData("see file:///", "Users/someone")]
    [InlineData("C:", "\\Users\\someone")]
    [InlineData("argus_", "live_abc")]
    [InlineData("-----BEGIN EC ", "PRIVATE KEY-----")]
    [InlineData("192.0.", "3.1")]
    [InlineData("2001:db9:", ":1")]
    [InlineData("https:", "//internal.example.dev/path")]
    [InlineData("someone@", "company.dev")]
    public void The_scanner_finds_private_details(string head, string tail) => Assert.NotEmpty(Check("text " + head + tail + " text"));

    [Theory]
    [InlineData("203.0.113.42, 198.51.100.10, 192.0.2.1 and 127.0.0.1")]
    [InlineData("2001:db8::1, ::1, fe80::1 and ::ffff:198.51.100.10")]
    [InlineData("https://api.panoptid.online/v1, http://localhost:8080 and https://argus.example.com")]
    [InlineData("user_42@example.com at 2026-12-20T12:00:00.000Z with System.Text.Json 8.0.6")]
    [InlineData("security@panoptid.online")]
    public void The_scanner_accepts_documentation_values(string text) => Assert.Empty(Check(text));

    [Fact]
    public void The_changelog_describes_this_version() =>
        Assert.Contains($"## [{ArgusSdk.Version}]", File.ReadAllText(Path.Combine(Root, "CHANGELOG.md")), StringComparison.Ordinal);

    [Fact]
    public void Security_policy_lists_current_major_version_as_supported()
    {
        var buildProps = File.ReadAllText(Path.Combine(Root, "Directory.Build.props"));
        var versionMatch = Regex.Match(buildProps, @"<VersionPrefix>(\d+)\.\d+\.\d+[^<]*</VersionPrefix>");
        Assert.True(versionMatch.Success, "Directory.Build.props must define a semantic <VersionPrefix>.");
        var major = versionMatch.Groups[1].Value;
        Assert.StartsWith(major + ".", ArgusSdk.Version, StringComparison.Ordinal);

        var security = File.ReadAllText(Path.Combine(Root, "SECURITY.md"));
        Assert.Matches(
            new Regex($@"^\|\s*{Regex.Escape(major)}\.x\s*\|\s*yes\s*\|\s*\r?$", RegexOptions.Multiline | RegexOptions.IgnoreCase),
            security);
    }

    private static IEnumerable<string> Check(string text)
    {
        foreach (var (what, pattern) in Forbidden)
        {
            if (pattern.IsMatch(text))
            {
                yield return what;
            }
        }
        foreach (var match in IPv4.Matches(text).Concat(IPv6.Matches(text)).Select(m => m.Value))
        {
            if (IPAddress.TryParse(match, out var address) && !IsDocumentary(address))
            {
                yield return $"the address {match}; use one from RFC 5737 or RFC 3849";
            }
        }
        foreach (var match in Link.Matches(text).Select(m => m.Value))
        {
            if (Uri.TryCreate(match, UriKind.Absolute, out var uri)
                && uri.HostNameType == UriHostNameType.Dns
                && uri.Host.Contains('.', StringComparison.Ordinal)
                && !IsKnown(uri.Host))
            {
                yield return $"a link to {uri.Host}";
            }
        }
        foreach (var host in Email.Matches(text).Select(m => m.Groups[1].Value))
        {
            if (!IsKnown(host))
            {
                yield return $"an email address at {host}";
            }
        }
    }

    private static bool IsKnown(string host) => PublicHosts.Contains(host) || ReservedHost.IsMatch(host);

    private static bool IsDocumentary(IPAddress address)
    {
        if (address.IsIPv4MappedToIPv6)
        {
            address = address.MapToIPv4();
        }
        var b = address.GetAddressBytes();
        return address.AddressFamily == AddressFamily.InterNetwork
            ? b[0] == 127 || (b[0], b[1], b[2]) is (192, 0, 2) or (198, 51, 100) or (203, 0, 113)
            : address.Equals(IPAddress.IPv6Any) || IPAddress.IsLoopback(address) || address.IsIPv6LinkLocal
                || (b[0], b[1], b[2], b[3]) is (0x20, 0x01, 0x0d, 0xb8);
    }

    /// <summary>
    /// The files git tracks or would add, without ignored ones, or <see langword="null"/> when git cannot tell.
    /// </summary>
    private static string[]? TrackedFiles(string root)
    {
        try
        {
            using var git = Process.Start(new ProcessStartInfo("git", "ls-files -z --cached --others --exclude-standard")
            {
                WorkingDirectory = root,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
            });
            if (git is null)
            {
                return null;
            }
            var errors = git.StandardError.ReadToEndAsync();
            var output = git.StandardOutput.ReadToEnd();
            git.WaitForExit();
            _ = errors.Result;
            if (git.ExitCode != 0)
            {
                return null;
            }
            var files = output.Split('\0', StringSplitOptions.RemoveEmptyEntries)
                .Select(name => Path.Combine(root, name.Replace('/', Path.DirectorySeparatorChar)))
                .Where(File.Exists) // deleted, but not yet committed
                .Where(path => !Path.GetRelativePath(root, path).Split(Path.DirectorySeparatorChar).Any(SkippedDirectories.Contains))
                .Distinct(StringComparer.Ordinal)
                .ToArray();
            return files.Length > 0 ? files : null;
        }
        catch (Exception e) when (e is System.ComponentModel.Win32Exception or InvalidOperationException or IOException)
        {
            return null; // no git
        }
    }

    private static IEnumerable<string> Files(string directory) =>
        Directory.EnumerateFiles(directory).Concat(Directory.EnumerateDirectories(directory)
            .Where(child => !SkippedDirectories.Contains(Path.GetFileName(child)))
            .SelectMany(Files));

    private static string FindRoot()
    {
        for (var directory = new DirectoryInfo(AppContext.BaseDirectory); directory is not null; directory = directory.Parent)
        {
            if (File.Exists(Path.Combine(directory.FullName, "Panoptid.Argus.sln")))
            {
                return directory.FullName;
            }
        }
        throw new InvalidOperationException("The tests must run inside the repository.");
    }
}
