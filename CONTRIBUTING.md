# Contributing to Gitberth

Bug reports, ideas and pull requests are welcome.

Gitberth is free for personal and noncommercial use under the [PolyForm Noncommercial License 1.0.0](LICENSE.md), and ObjectState licenses it to businesses. So that a contribution can ship in both, by submitting one (a pull request, a patch, or code in an issue) you agree that:

1. You wrote it, or otherwise have the right to submit it under these terms.
2. You grant ObjectState a perpetual, worldwide, non-exclusive, royalty-free, irrevocable license to use, copy, modify, distribute and sublicense your contribution, under the PolyForm Noncommercial License, a commercial license or any other terms, along with a license to any of your patent claims that the contribution covers.
3. You keep the copyright in your contribution.

Questions about licensing go to business@objectstate.com.

## Testing a change

- The tests run on your own machines, not on GitHub: run them before you push. `dotnet test tests/Gitberth.Tests` runs
  the unit tests, and `dotnet test tests/Gitberth.Cli.Tests` the `gitberth` command line's (`src/Gitberth.Cli`), each
  command against an in-process stand-in of the API.
- A unit test never reaches a real host. The test run sends git and .NET's HTTP clients through a trap that refuses
  every request (`NetworkGuard`; git over ssh is refused outright), and `NetworkGuardTests`, which runs after the rest,
  fails when a test tried, saying where it was going. A test that needs a host's answers gets a stand-in: a
  `GitClient` with a `Runner`, an `HttpClient` on `FakeHttp`.
- The end-to-end tests run Gitberth in a Docker engine of its own (or a rootful Podman one, `E2E_INSTANCE=p`) against
  stand-ins for GitHub and Cloudflare. Testing a
  change takes 10 minutes in all: on a Docker host that allows privileged containers, `sh tests/e2e/run.sh impact`
  runs the unit tests, then the scenario tests your change touches and a short smoke, as many as fit, and lists what
  it left for the full suite. `sh tests/e2e/run.sh plan` shows which, and why. From Windows,
  `tests/e2e/remote.ps1 -DockerHost <user@host>` runs any of it on such a host over SSH. See tests/e2e/README.md.
- The whole suite is on demand, before a release: `sh tests/e2e/run.sh full --lanes 2`, about an hour.
  `sh tests/e2e/run.sh coverage --lanes 2` measures it too, line by line (tests/e2e/README.md, "Coverage").
- Moving code or adding a feature area may need a rule in `tests/e2e/impact.toml`; `python3 tests/e2e/impact.py check`
  checks the map.

### Engines and their contract tests

Gitberth reaches every engine through one Docker-shaped middle layer (`src/Gitberth/Engines`): this host's Docker or
Podman, and Proxmox VE servers. `ArchitectureTests` keeps the engines' own clients inside `Docker/` and `Engines/`, and
every engine choice explicit: dependency injection hands out the engines (`IEngines`, and `HomeEngine` for what only
ever runs on this host), never one of an engine's faces on its own, and nothing outside those folders runs a docker
command line itself (it asks a face by name: `IDockerCli.LogsAsync`, `RunContainerAsync`…). The engine contract
(`tests/Gitberth.Tests/Engines/Contract`) is one set of tests every engine must pass, against a real one: containers
made, started, stopped, renamed and inspected, their environment, ports and addresses, volumes, commands, files, logs,
stats and events, and errors such as a name that's taken. A plain `dotnet test` skips them all: each class
runs only when its engine is named, and each test is skipped on an engine that can't do what it needs (the engine's
`Can`).

- **Docker or Podman** (`HomeEngineContractTests`): `GITBERTH_CONTRACT_ENDPOINT` names the engine as `DOCKER_HOST` would
  (`unix:///var/run/docker.sock`), and `GITBERTH_CONTRACT_KIND=podman` says it's Podman (Docker otherwise). The docker CLI
  must be on the PATH. Over `tcp://`, the engine must be on this machine's loopback: the unit tests' network guard
  refuses every other host. The tests make their own containers and volumes there, and remove them.
- **Gitberth's agent** (`AgentContractTests`): the published agent as the first process of throwaway containers that
  run the sample app its class describes, reached only through Gitberth's own Docker client with their key.
  `GITBERTH_AGENT_CONTRACT` names them (`image=host` pairs, such as an Alpine and a Debian one),
  `GITBERTH_AGENT_CONTRACT_KEY` is their key, and `GITBERTH_AGENT_CONTRACT_DOCKER` the Docker engine they run on.
- **A Proxmox test server** (`ProxmoxContractTests`, and `ProxmoxDeployContractTests` for deploys): they need an API
  token, which they read from a file of `PVE_TOKEN_ID=` and `PVE_TOKEN_SECRET=` lines that `GITBERTH_CONTRACT_PROXMOX`
  names (keep it outside the tree, readable only by you; the tests never print it), and the server's address in
  `GITBERTH_CONTRACT_PROXMOX_ADDRESS` (`host:port`). `GITBERTH_CONTRACT_PROXMOX_NODE`, `_TEMPLATES`, `_DISKS` and
  `_BRIDGE` pick the node (the first online one), the storages (`local` and `local-lvm`) and the bridge (`vmbr0`). The
  deploy tests also need `GITBERTH_CONTRACT_PROXMOX_IMAGE`: a `docker save` archive of the sample app with the agent
  layer, as their class describes. Without the token and the address, they're skipped.

**Tests on a Proxmox server touch only what they made.** Use a test server, never one whose guests matter. Every
container a test makes takes a free number from 9000 to 9099, and goes at the end, with its disks and templates,
whatever happened; a test changes no other guest. The contract's containers are tagged `gitberth-test` and named
`gbcontract-…` and `gb-gbc-…`, their templates `gbcontract-…` and `gitberth-gbc-…`. Scenario 51 of the end-to-end tests,
an app deployed to a server, uses the same numbers, with names starting `gb-gbe2e-` and templates `gitberth-gbe2e-`,
and takes its token on stdin: see tests/e2e/README.md. Keep 9000 to 9099 free on the test server for them.

### Waiting in tests

A test that sleeps a fixed time and then asserts fails on a busy machine and wastes time on an idle one. So:

- Never assert after a fixed sleep. Wait on what you're waiting for: an event (`AuditWaits.RecordedAsync` for an audit
  entry, a task's `WaitAsync`), or a condition with `Eventually.UntilAsync`, which polls every 25 ms. Their limits
  (a minute) only guard against a hang: a passing test never waits them out.
- Play retry schedules and timers with a clock: `HeldClock` holds each wait until the test lets it go, so the schedule
  is asserted wait by wait and things change while the code is parked; `FakeClock` lets every wait pass at once.
- A short sleep is fine only to show that something *doesn't* happen. `WaitingTests` fails on a unit test that sleeps a
  fixed second or more.
- In the end-to-end scenarios, every wait goes through `e2e.wait.until`, and a check of timing asserts what caused it,
  never how many seconds it took (see tests/e2e/README.md).
