# Sharptillery

Sharptillery is a command-line HTTP load testing tool for .NET. It sends requests from a set of virtual users, prints latency and error statistics to the console, and can write an HTML report.

[![NuGet](https://img.shields.io/nuget/v/nyviken-sharptillery.svg)](https://www.nuget.org/packages/nyviken-sharptillery)

![Sharptillery HTML report](https://raw.githubusercontent.com/glideroggan/sharptillery/main/docs/images/report.png)

## Install

The .NET 10 SDK is needed to install the tool, because `dotnet tool install` is an SDK command.

```powershell
dotnet tool install -g nyviken-sharptillery
```

Upgrade with `dotnet tool update -g nyviken-sharptillery`.

## Quick start

Run 4 virtual users against an endpoint for 10 seconds and write an HTML report named `report.html`:

```powershell
sharptillery -t https://example.com/api/endpoint -m GET -c 4 -d 00:00:10 -o report
```

Use `-n` instead of `-d` to send a fixed number of requests. Use `-d` or `-n`, not both. Run `sharptillery --help` for the full list.

| Option | Meaning |
|--------|---------|
| `-t, --target` | Target URL (http or https) |
| `-c, --clients` | Virtual users (parallel clients), default 1 |
| `-n, --requests` | Maximum number of requests |
| `-d, --duration` | Run length, `HH:MM:SS` |
| `-T, --timeout` | Per-request timeout, `HH:MM:SS`, default 5 seconds |
| `-m, --method` | HTTP method: GET, POST, PUT, DELETE, PATCH, HEAD or OPTIONS (default GET); any other value is an error |
| `-b, --body` | JSON body content; single quotes may stand for double quotes around strings. Invalid JSON is an error |
| `-H, --header` | Header as `Name:Value`, can be repeated. A value without a colon or without a name is an error. `Content-*` headers (such as `Content-Type`) go on the request body |
| `-o, --output` | Report name without extension: an HTML report (`name.html`), or a CSV file (`name.csv`) with `-e csv`. Either way the run also saves `name.json` beside it, for `compare` (see below) |
| `-e, --extension` | Report type: `html` (default) or `csv`; any other value is an error. `csv` has one row per request, written while the run goes: `timeline_ms,phase,status,latency_ms,error_type,response_bytes`. `timeline_ms` is when the answer was processed on the run's timeline, the same time the HTML report plots; `status` is 0 when there was no response; `response_bytes` is the response's `Content-Length` header, empty when the server sent none (a chunked answer has no `Content-Length`) |
| `-y, --yaml` | Run a YAML scenario file (see below) |
| `-r, --rps` | Target requests per second, on one schedule shared by the clients (see below) |
| `-A, --autotune` | Find the highest sustainable RPS (duration mode only) |

### Rate limiting with `-r`

All clients share one schedule: request n is due at the start + n / rps. A free client takes the next request and waits until it is due, so a slow response does not lower the rate as long as another client is free. When every client is busy, the requests that fall due are sent as soon as a client is free again, and the run catches up.

```powershell
sharptillery -t https://example.com/api/endpoint -c 10 -r 100 -d 00:00:30
```

Each client sends one request at a time, so `-c` clients at a latency of L can send at most `-c` / L requests per second: 10 clients at 50 ms can do 200 req/s. When the clients cannot keep up, the run ends with one line that says so, for example `Rate: target 100 req/s, reached 40 req/s. 2 clients at 50 ms per request can do at most 40 req/s; more clients (-c) can reach the target.` Latency is measured from the moment a request is sent, also when it was sent late because every client was busy.

`-r` applies to flags mode and to single-request YAML phases; each phase starts its own schedule. A flow YAML (several steps, a `think` or captures) is refused with `-r`, because a flow run has no rate schedule.

## YAML scenarios

A YAML file describes phases (virtual users and duration per phase) and a flow that each virtual user runs in order. A `think` step pauses for the given number of seconds.

```yaml
settings:
  target: "https://example.com"
  timeout: 5

phases:
  - name: "Flow Test"
    duration: 10
    vu: 3

scenarios:
  - name: "Multi-step flow test"
    flow:
      - get:
          url: "/api/endpoint"
      - think: 1
      - get:
          url: "/api/endpoint"
```

Run it with:

```powershell
sharptillery -y flow.yaml -o report
```

Each phase prints a progress line every second and a completed line. After the last phase the run prints the same latency summary and percentiles as a flags run, over every phase together.

### What a YAML file can hold

The file is checked before any request is sent. A key that is not in the list below is an error that names the key and its line, so nothing in the file is ignored without a word.

| Key | Meaning |
|-----|---------|
| `settings.target` | Base URL; each step's `url` is added to it |
| `settings.timeout` | Per-request timeout in seconds. A blast-mode file uses it in place of `-T`; flow mode ignores `-T` and uses `settings.timeout`, or 5 seconds when it is not set |
| `settings.report` | Report type, as `-e`: `html` or `csv`. A typed `-e` wins, and `-o` still turns the report on |
| `settings.thresholds` | Limits the report judges the run against, for a PASS or FAIL (see below) |
| `phases` | Run one after another. Each has `name`, `vu` (users) and either `duration` (seconds) or `requests` |
| `requests` | The total for the phase, shared by its users (`requests: 2` with `vu: 5` sends 2). Think steps do not count |
| `duration` | Ends the phase when it runs out, also in the middle of a step: a request still waiting is counted as "cancelled at phase end", not as an error |
| `scenarios` | Exactly one scenario, with a `name` and a `flow` |
| flow steps | `get`, `post`, `put` or `delete` with `url`, `headers`, `json` or `body`, and `capture` (`json: "$.path"` or `header: Name`, with `as: variable`); or `think: <seconds>` |

Older files may still use `settings.phases` (instead of top-level `phases`) and `settings.requestTimeoutSeconds` (instead of `settings.timeout`); both are read.

`{{ variable }}` in a `url`, header value, top-level `json` value or `body` is replaced by a captured value. `Content-*` headers (such as `Content-Type`) go on the request body and replace the default type of a `json` body.

A flow of one request without captures runs in blast mode, the same loop as a flags run. Any other flow runs per user: each user runs the steps in order, with its own cookies and captured values.

Not supported, and an error when the file has it:

- several scenarios (weighted scenarios); `weight` on the one scenario is accepted and has no effect;
- Artillery's arrival-rate phases: `arrivalRate`, `arrivalCount`, `rampTo`, `maxVusers`;
- `excludeGraph`: every phase is in the report;
- `settings.report` other than `html` or `csv`.

## The report: pass or fail

The HTML report opens with a verdict, then shows the key numbers, p50/p90/p99 per second, a latency histogram (10 ms bins of the OK requests, the last bin 400 ms and over), status codes, requests and errors per second, and p99 per phase. It follows the system's light or dark setting.

The verdict comes from `settings.thresholds` in the YAML file:

```yaml
settings:
  target: "http://localhost:8080"
  thresholds:
    p99: 250ms     # the run's p99 latency is at most 250 ms
    p90: 120       # milliseconds; "ms" is optional
    errors: 1%     # at most 1% of the requests failed (the percent sign is needed)
    avgRps: 150    # the run's average requests per second is at least 150
```

Each threshold is judged over the whole run: the run's overall p99 against the p99 limit, and so on. A value on the limit passes (`errors: 0.7%` passes with exactly 7 errors in 1,000 requests). A run without one OK request has no latency, so a `p99` or `p90` threshold is not met. The report says PASS when every threshold is met and FAIL when one is not, with a chip per threshold (value against limit). On the latency chart a broken latency threshold shades the seconds over the limit and marks the first one; that mark does not decide the verdict. Without `settings.thresholds` the report shows no verdict. A value that cannot be read (`p99: fast`, `errors: 1` without `%`, `avgRps: 0`) or another key under `thresholds` is an error before any request is sent. Thresholds come from the YAML file only; a flags run has no verdict.

## Comparing two runs

Every run with `-o name` saves `name.json` beside its report: when the run started, the method, the thresholds, the summary and the per-second series. An earlier run file of that name is replaced; any other `name.json` (say `-o appsettings` next to your `appsettings.json`) is left alone, and the run says on stderr that it did not write one. `compare` reads two of them:

```mermaid
flowchart LR
  A["run -y before.yaml -o before"] --> AH[before.html] & AJ[before.json]
  B["run -y after.yaml -o after"] --> BH[after.html] & BJ[after.json]
  AJ & BJ --> C["compare before.json after.json -o compare"]
  C --> T[table in the terminal] & CH[compare.html]
```

```powershell
sharptillery compare before.json after.json
sharptillery compare before.json after.json -o compare
```

It prints each run's verdict and a line per metric (requests, average RPS, p50, p90, p95, p99, max latency, error rate, 5xx, timeouts, mean response size) with the change from the first file to the second, for example:

```text
metric                 a          b    change
requests          12,450     13,269     +6.6%  better
p99              95.9 ms   259.2 ms   +170.3%  worse
timeouts               2          0   -100.0%  better
mean size          560 B      560 B     +0.0%  same

3 better, 7 worse, 1 same (under 2% counts as same)
```

A change under 2% either way counts as the same. Better or worse follows the metric: more requests and a higher rate are better; latency, errors, 5xx and timeouts are better lower. The mean response size has no better side, so a change there is "changed". A metric one file lacks is "missing"; a change from 0 has no percentage ("from 0"). With `-o name` it also writes the compare page, `name.html`: the same table with ✓, ✕ or ≈ beside each signed change, each run's verdict, b's thresholds beside the metrics, and p99 per second of both runs. A file that is not a run file is an error that names it, and the exit code is 1.

## Development

`src/SharpArtillery` is the tool. `src/testapi` is a small target API with an endpoint that can simulate errors and slow responses, useful for trying the tool locally:

```powershell
dotnet run --project src/testapi --urls http://localhost:8080
dotnet run --project src/SharpArtillery -- -t "http://localhost:8080/Test/get?simulateErrors=1" -m GET -c 4 -d 00:00:10 -o report
```

Run the tests with `dotnet test Sharptillery.sln`. They need no network and no test API.

### Publishing

`publish.ps1` (or `publish.cmd`) packs the tool and pushes it to NuGet. It reads the NuGet API key from outside the repo folder: the `NUGET_API_KEY` environment variable, or else the file `%USERPROFILE%\.config\sharptillery\nuget.key` with the key on one line. The script runs on Windows. It never reads a `.env` file. Without either it stops before building and names both places.

Planned work and ideas are in [docs/roadmap.md](https://github.com/glideroggan/sharptillery/blob/main/docs/roadmap.md).

## License

MIT. See [LICENSE](https://github.com/glideroggan/sharptillery/blob/main/LICENSE).

The HTML report and the compare page draw their charts as inline SVG with the tool's own code, written into every page, so a page opened without a network still shows its charts. They use no third-party chart library.
