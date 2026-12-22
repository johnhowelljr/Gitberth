# Environments that last (staging)

A Git app can have environments besides production, such as **staging** or **qa**, like Vercel's custom environments.
Each one follows a branch, deploys on every push to it, and stays up: it never expires, as a
[preview](previews.md) does. It has its own container, its own address, its own variables and its own database. When
it's ready, **Promote** it, and production builds the same commit.

```mermaid
flowchart TD
    push["A push to staging"] --> env["staging builds that commit,<br/>with its own variables"]
    env --> check["Try it on its own address"]
    check -->|"Promote"| prod["Production builds the same commit,<br/>with production's variables"]
```

## Add an environment

1. Open the Git app and click the **Environments** tab.
2. Click **Add environment**.
3. Fill in:

| Field | What it is |
|---|---|
| **Name** | How it's called: lower-case letters, digits and `-`, such as `staging`, `qa` or `uat-2`. Its variables, its container and its address use it. `production`, `preview` and `development` are taken. |
| **Branch** | The branch it follows, such as `staging`, or a pattern such as `release/*` (see [Branches and patterns](#branches-and-patterns)). Not production's branch. |
| **Its database** | **None of its own**, **An empty one** or **A copy of production's**. See [Databases](#databases). |
| **Site name** | Shown when [Sites](sites.md) have a domain: its address under it, such as `inkwell-staging`. Empty: none. |

4. Click **Add environment**. Its first deploy starts within seconds, from the newest commit of its branch.

An app has at most 10 environments: each is a container that runs all the time.

## What an environment is

An environment is an app of its own, kept off the Apps list and shown on its app's **Environments** tab:

- Its container is `gb-<app>-<name>` (`gb-inkwell-staging`), with its own image repository and its own volumes.
- Before each deploy it takes the app's settings again: the build, the build settings, the limits, the health check, the
  ports, the volumes and the networks. Like a preview, it never mounts the app's host folders and never gets its host
  devices or privileged mode, so it can't write into production's files. Nor does it get the app's capabilities beyond
  Docker's own, security options, sysctls or GPUs, unless an Owner or Admin gives them to its previews and environments
  (see [Extra permissions](previews.md#extra-permissions)).
- A push to its branch deploys it as one to production's branch deploys production: the app's
  [build filters](deploys-and-rollbacks.md#build-filters), its ignored build step, and **Wait for checks** apply. It
  waits for your CI as production does, whatever the previews' choice says.
- It deploys on a push even when production itself is deployed by hand (**Deploy on push** off), so staging can follow its
  branch while production moves only by **Promote**.
- Stopped from its page, it isn't deployed on a push until it's started again.

Its own page has a banner that names its app and its branch, with **Variables**, **Promote to production…** and
**All environments**. It has no **Settings** or **Environment** tab: those are its app's.

### Branches and patterns

- A branch name (`staging`) is followed as it is. Two environments can't follow the same branch.
- A pattern follows several branches: `*` stands for any characters, `/` included, and `?` for one. `release/*` follows
  `release/1.2` and `release/1.2/hotfix`. The environment deploys the matching branch that got the newest commit, and
  its row says which one it runs. When two matching branches get commits between two of Gitberth's looks, it takes one
  of them (the last by name). After Gitberth restarts, it stays on its branch until a matching branch gets a new commit.
  A new environment with a pattern that matches several branches waits for the next push to one of them.
- Production's branch is never an environment's, and a branch an environment follows gets no
  [branch preview](previews.md#turn-previews-on).

## Its address

- A LAN port of its own, as a preview has, shown on its row.
- A domain of its own when domains are on and the app has a main domain: the first label with `-<name>` added
  (`app.example.com` gives `app-staging.example.com`), so Cloudflare's free certificate covers it. It's protected by
  Cloudflare Access as previews' domains are (**Protect previews' domains** in **Settings** › **Previews**).
- A site name under the sites' domain, when you gave one in **Add environment** (or later on its **Network** tab).
- More domains of its own on its **Network** tab.

## Variables

An environment gets its app's variables for **All deploys**, and its own: on the app's **Environment** tab, choose the
environment's name at the end of a variable's row. Its own value of a name wins over the one for all deploys. It never
gets the **Production** or **Previews** values.

| Scope | Production | Previews | staging |
|---|---|---|---|
| **All deploys** | yes | yes | yes |
| **Production** | yes | no | no |
| **Previews** | no | yes | no |
| **staging** | no | no | yes |

- [Shared variables](environment-variables.md#shared-variables) follow the same rule: one for an environment's name
  reaches every app's environment of that name.
- The repo's variables in GitHub, Forgejo, Gitea or Bitbucket reach every deploy. A GitLab project's CI/CD variable whose
  environment scope is the environment's name (`staging`) reaches it, over the `*` one; a protected one reaches
  production only.
- Vercel's variables say `VERCEL_ENV=preview` and `VERCEL_TARGET_ENV=staging`, as on Vercel.
- A changed variable reaches the environment with its next deploy: its next push, or **Redeploy** on its row.

`gitberth env pull --app inkwell --environment staging` writes the variables staging gets into `.env.local` (see
[The command line](cli.md)).

## Databases

What **Its database** says, for each of the app's own databases (**Settings** › **Databases**):

- **None of its own**: it gets none. A variable that would give it production's database (`DATABASE_URL` for all
  deploys, say) stops its deploys until it has a value for the environment on the Environment tab.
- **An empty one**: a database of its own, empty, kept as long as the environment lasts.
- **A copy of production's**: a database of its own with production's data copied in when it's made; a Redis of its own
  starts empty.

As for previews, a variable that names a database and would reach the environment with production's value stops its
deploy before anything is built. See [Production's database](previews.md#productions-database).

## Promote to production

On the **Environments** tab, click **⋯** on the environment, then **Promote to production…** and **Promote** (or
**Promote to production…** on its page). Production builds the commit the environment runs again, with production's
variables, and stays on it until its own branch gets a new commit or you deploy it by hand, exactly as
[a preview's Promote](previews.md#promote-to-production) does. The environment keeps running.

## Remove an environment

Click **⋯** on it, then **Remove…**. Its container, images and volumes go, its own databases with their data, its domain,
and the variables you gave it on the Environment tab. Pushes to its branch don't deploy anywhere after that. Production
isn't touched. Removing the app removes its environments too. Turning previews off doesn't.

## From the API and AI agents

`list_environments`, `add_environment`, `promote_environment` and `remove_environment`, and `set_env_vars` with an
environment's name as a variable's scope. See the [API reference](../reference/api.md).

## Limits

- An environment takes a changed variable with its next deploy, not at once.
- Scheduled jobs and release commands are the app's: an environment runs its app's release command before each of its
  versions, but not its scheduled jobs.
- An environment of an app on a [Proxmox server](proxmox-servers.md) runs on the same server. An app with environments
  isn't moved to or from a server: remove its environments first, move it, then add them again.
- Its commit status on your Git host is named after its app and its name (`Gitberth: inkwell (staging)`).
- Restoring an app from a backup brings back its variables for its environments, not the environments themselves: add
  them again on its Environments tab, and they take those values.
- `gitberth promote` promotes previews; promote an environment from its Environments tab or with `promote_environment`.

## Related

- [Preview deployments](previews.md)
- [Environment variables](environment-variables.md)
- [Deploys and rollbacks](deploys-and-rollbacks.md)
- [Move in](move-in.md)
