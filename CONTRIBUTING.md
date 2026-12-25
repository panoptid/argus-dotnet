# Contributing

Thank you for helping to improve the PanoptID Argus .NET SDK.

## Getting started

You need the .NET SDK 8 or 10.

```bash
git clone https://github.com/panoptid/argus-dotnet.git
cd argus-dotnet
dotnet build -c Release
dotnet test -c Release
dotnet pack -c Release   # writes to artifacts/
```

The tests need no network access and no credentials: they run against servers on
loopback ports. Continuous integration runs them with the .NET 8 and the .NET 10 SDK. A
machine without the .NET 8 runtime runs the `net8.0` tests on a newer one.

| Project | Contents |
|---|---|
| `src/Panoptid.Argus` | The client |
| `src/Panoptid.Argus.DependencyInjection` | `AddArgusClient` and the `IDistributedCache` adapter |
| `src/Panoptid.Argus.Doctor` | The `argus-doctor` tool |
| `tests/Panoptid.Argus.Tests` | All tests |
| `tests/Panoptid.Argus.NetStandard.Tests` | The same tests against the netstandard2.0 builds |

## Rules of this code base

**Dependencies.** `Panoptid.Argus` references nothing on `net8.0` and only
`System.Text.Json` on `netstandard2.0`; a test keeps it that way. An integration with
`Microsoft.Extensions.*` belongs in `Panoptid.Argus.DependencyInjection`, one with another
library in an example.

**Compatibility.** The code must build with the .NET 8 SDK and for both target
frameworks. Public types keep the same members on both; package validation fails the
build otherwise.

**Behaviour.**

- Fail open. Evaluations and outcome reports catch every exception, respect their timeout
  and return a usable value. Only constructors and start-up validation report
  configuration errors.
- Every `await` in the libraries uses `ConfigureAwait(false)`; the analyzers insist.
- Never log or send a phone number, an account id, a device id, a secret or a response
  body. An IP address is sent, but never logged.
- Send only fields defined by the API contract. The server rejects unknown ones.

**Public repository hygiene.** `RepositoryHygieneTests` checks every file git tracks:

- endpoints are `https://api.panoptid.online`, `*.example.com` or loopback;
- IP addresses come from the documentation ranges `192.0.2.0/24`, `198.51.100.0/24`,
  `203.0.113.0/24` and `2001:db8::/32`;
- phone numbers are obviously synthetic, such as `+12025550100`;
- no real credential, private host name, home directory path or data of a real person,
  not even in a commit message.

## Updating the phone prefix tables

`PhoneCountryTables.cs` holds the country tables of the Argus server, so that both sides
resolve a phone prefix to the same country. The server treats the prefix as
authoritative, so a difference would make the two disagree about the same number.

When the tables of the server change:

1. Update `PhoneCountryTables.cs` and, independently, the fixture
   `tests/Panoptid.Argus.Tests/Fixtures/phone-country-tables.json`.
2. Update the sizes in `PhoneTests` and add the server's new test cases.
3. Compare both against the canonical `dial_codes.json` fixture:
   `ARGUS_DIAL_CODES_JSON=<path to dial_codes.json> dotnet test -c Release`.
4. Release it as a minor version with a changelog entry.

## Changing the hashing or normalization rules

Argus accumulates history per hash. A change that alters the hash of an existing input
(trimming, lower-casing, phone normalization, the HMAC message) silently resets that
history for every integration, and makes this SDK disagree with those for other
languages. Such a change needs a major version, the same change in every PanoptID SDK and
new golden vectors in the tests, in `argus-doctor` and in the README.

## Pull requests

- Branch from `master`; never commit to it directly.
- Add or update tests with every behaviour change, and a `CHANGELOG.md` entry under an
  `Unreleased` heading.
- Run `dotnet format` before you commit.
- Keep one topic per pull request. Conventional commit prefixes (`feat:`, `fix:`,
  `docs:`, `chore:`) are appreciated.
- All CI checks must pass.

## Releasing

Set `VersionPrefix` in `Directory.Build.props` and `ArgusSdk.Version`, which a test
compares, date the changelog entry, merge, then push the annotated tag `vX.Y.Z`. Pushing
a `v*` tag triggers the **Publish to NuGet** GitHub Actions workflow, which can also be
triggered manually via `workflow_dispatch`. Its `build` job builds, tests and packs without
any publishing permission and uploads the packages. Its `publish` job, the only one allowed
an OIDC token, checks that the commit is on `master`, downloads exactly those packages and
pushes all three with their symbols to NuGet.org through NuGet Trusted Publishing
(`NuGet/login` with the `NUGET_USER` repository secret, no static NuGet API key). Tag the
merged commit: a tag on a commit outside `master` is refused. The Trusted Publishing policy
names no environment, so the job must not declare one.

## Reporting bugs

Open an issue with the SDK version, the .NET version and, for connection problems, the
output of `argus-doctor`. Remove secrets, phone numbers and customer data first. For
security problems follow [SECURITY.md](SECURITY.md) instead.
