# Sample projects

The smallest project of each kind Gitberth builds, kept as a regression suite.

- **On every test run.** `dotnet test` detects each sample (`SampleTests`) and checks the result against its `sample.json`: the kind, the title and the container port.
- **On Docker.** `check-remote.ps1` builds each sample with the Dockerfile Gitberth generates for it, starts it, and checks that it answers. Run it after changing detection or a template:

  ```powershell
  ./tests/samples/check-remote.ps1 -Target root@<docker host> -Key <ssh key>
  ./tests/samples/check-remote.ps1 -Target root@<docker host> -Only python-fastapi, node-express
  ```

  On the Docker host itself, `check-on-docker.sh <samples> <generated> [name …]` does the same with Dockerfiles you've already generated (`GITBERTH_SAMPLES_OUT=<dir> dotnet test --filter Writes_each_samples_dockerfile_for_the_docker_check`). Containers only listen on 127.0.0.1, and every image and container is removed afterwards.
- **To look at them.** With `-Keep` (`--keep` on the host), each sample that answers stays running as `sample-<name>` on the host's address, from port 9101 up, with an index of them on port 9100. A new run replaces the samples kept from the last one. `-Clean` (`--clean`) removes them and their images.

## sample.json

| Field | Meaning |
|---|---|
| `kind` | The `ProjectKind` detection must give, like `Python` or `NextJs`. |
| `title` | Text the detected title must contain, like `FastAPI`. |
| `port` | The container port detection must give; `null` for a worker. |
| `appDir` | The app's folder, for a sample laid out like a monorepo. Optional. |
| `path` | What the Docker check requests. Default `/`. |
| `expect` | Text the answer must contain. |
| `env` | Variables the container gets in the Docker check. Optional. |
| `worker` | `true` for an app with no HTTP: the Docker check only makes sure it keeps running. |
| `builder` | `railpack` for a project only Railpack builds (`railpack-*`): detection must hand it over (kind `Unknown`, Gitberth's catch-all), and the Docker check leaves it out. Optional. |
| `railpackProvider` | With `builder`: the Railpack provider whose files the sample has (`shell`, `elixir`, `gleam`, `cpp`, `zig`). |

The `railpack-*` samples are detection samples only: Elixir and Gleam compile Erlang, and C/C++ and Zig fetch their tools,
from GitHub's downloads, which neither these tests nor the end-to-end rig reach. The end-to-end rig builds one Railpack
app, the shell script in `tests/e2e/apps/railpack-shell`.

## Advisories with no fix to take

Every range starts at a fixed release. These packages come in through a framework that pins them, and the fix is in a
major the framework can't use yet. They're build or test tooling, or code Gitberth's build doesn't run:

| Sample | Packages | Why it stays |
|---|---|---|
| `node-cra` | nth-check 1, postcss 7, svgo 1, serialize-javascript 4 and 6, underscore 1.13.6, uuid 8, webpack-dev-server 4, webpack-dev-middleware 5, @tootallnate/once 1 | react-scripts 5.0.1 is Create React App's last release. All of it is build, dev-server or test tooling; the site it builds is static files. |
| `node-strapi` | zod 3, react-router 6, glob 13, minimatch 10, @hono/node-server 1 | Strapi 5 pins these majors. |
| `node-nuxt` | minimatch 10 | Nitro's archiver pins it. |
| `node-astro-vercel` | path-to-regexp 6.1.0 | @astrojs/vercel pins it. Gitberth's build swaps that adapter for @astrojs/node, so it never runs. |
| `rust-actix` | h2 0.3, cookie 0.16 | actix-web 4 uses these majors, and there's no actix-web 5. |
| `go-gin` | golang.org/x/mod 0.27.0 | quic-go's tooling asks for it. No package of it is built, and `go mod tidy` leaves it out. |

## Adding one

- **One sample for each framework or layout Gitberth supports**, named `<language>-<framework>` (`python-fastapi`, `node-express`).
- **As small as the framework allows.** One route that answers with a sentence naming the framework ("Hello from FastAPI"), and the fewest files and dependencies that still make it a real project of that kind.
- **Versions are pinned to a major** (`^16.4.5`, `fastapi>=0.115,<1`), so a new upstream release can't quietly change what the suite tests. Leave out lockfiles unless the sample is about one.
- **The floor is a fixed release.** With no lockfile, Dependabot judges the range itself, so the lowest version a range allows must be past every known advisory: `^16.4.5`, not `^16.0.0`. When an advisory has no fix in the sample's major, move the sample to the next major that has one.
- **It's built from its own folder**, as Gitberth would build it from a repo. `appDir` points at the app when the sample is laid out like a monorepo.
