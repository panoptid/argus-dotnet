# argus-doctor

Checks a host before it goes live with the
[PanoptID Argus .NET SDK](https://github.com/panoptid/argus-dotnet). Runs on .NET 8 or
newer.

```bash
dotnet tool install --global Panoptid.Argus.Doctor
export ARGUS_API_KEY=...
argus-doctor
```

It verifies that the endpoint is reachable and healthy, measures new and pooled
connections and recommends timeouts, checks the API key with a read-only call, verifies
the HMAC-SHA256 test vectors and compares the clock with the server's. It prints no
secret.

| Option | Environment | Meaning |
|---|---|---|
| `--base-url` | `ARGUS_BASE_URL` | Endpoint, default `https://api.panoptid.online` |
| `--api-key` | `ARGUS_API_KEY` | API key; prefer the environment, command lines are visible to other users |
| `--probe-ip` | | Address to look up, default `203.0.113.42`, which is reserved for documentation |
| `--samples` | | Measured requests per connection mode, 3 to 100, default 20 |
| `--no-network` | | Skip network, latency, API key and clock checks |
| `--json` | | Report as JSON (canonical schema v2: `schema_version: 2`, `sdk: "argus-dotnet"`, `recommended_timeouts_ms.eval_timeout`) |
| `--version` | | Print the version |

The exit status is 0 when no check failed, 1 when one did and 2 on a usage error.
