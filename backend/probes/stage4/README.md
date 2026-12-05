# Stage-4 execution feasibility probes

Trusted synthetic experiments only. These programs are not registered with the game or
exposed to uploads. In particular, the native .NET and CPython candidates intentionally
demonstrate why cancellation/tracing is not an isolation boundary.

- `dotnet/`: .NET 10 Task/cancellation and obsolete ControlledExecution probes. The
  SYSLIB0046 suppression is confined to this standalone experiment, not the application.
- `python_player.py`, `python_host.py`: CPython trace budget and C++/Wasmtime hosts.
- `cpp_player.cpp`: WASI reactor with persistent Player, exception/RAII/stack/resource cases.
- `tools.lock.json`, `prepare_tools.py`: official portable tools pinned by SHA-256,
  unpacked only under ignored `artifacts/runner-stage4-tools`.

The parent has a separate watchdog for failed experiments. Reaping an unresponsive
probe is a **failed gate**, never reported as a successful 500ms game timeout. Production
game/registry/limits remain unchanged. Raw source bytes remain files.

## Reproduce on Windows x64

Prerequisites: Node >=18.20, .NET SDK 10, Python 3.12 with its standard library,
and the repository's installed npm dependencies. The pinned wheel is Windows x64;
this is not a Linux/container deployment verification. Allow at least 5 GiB free.

From the repository root:

```powershell
python -I backend/probes/stage4/prepare_tools.py
npm run runner:gate
npm run runner:gate:check
```

The first command downloads the official WASI SDK (~590 MB compressed) and Wasmtime
wheel (~8 MB), verifies the pinned SHA-256 hashes, then extracts under `artifacts`.
It does not use pip or change PATH/global installs. Downloading needs network access;
subsequent runs can use the verified local archives. Set `COINHUNTER_PROBE_PYTHON`
to a Python executable path if `python` is not the intended interpreter.

The gate runs trusted synthetic fixtures for several minutes and deliberately starts
CPU-bound/large-allocation children. Its watchdog reaps only its own children. Do not
send user uploads to these hosts: native .NET/CPython and the compiler are deliberately
not secure sandboxes. Socket fixtures construct/dispose without connecting. File
fixtures read only the sentinel created by this experiment.

Outputs stay in ignored `artifacts/runner-stage4/`; the standalone .NET build goes
to `artifacts/runner-stage4-dotnet/`, avoiding DLLs of running application servers.
The app does not import this directory. The gate command returning zero means the
experiment completed, **not** that a new language passed selection. Evidence checks
also verify expected negative findings and do not register a language.

See [results and adoption decisions](../../../docs/runner-stage4-results.md) and the
[archived measured report](../../../docs/benchmarks/runner-stage4-2026-11-15.json).
Benchmarks include production JS vs prototype native hosts with different measurement
boundaries; they are not a fair language speed ranking. Only passing candidates can
advance to production preparation/cache and runner work.
