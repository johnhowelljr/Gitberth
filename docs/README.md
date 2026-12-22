# Gitberth documentation

Gitberth runs apps in Docker (or Podman) on your home server, and in containers of their own on the Proxmox VE servers you add, and gives every container on them one place to be managed: a web page where you add apps, change their settings, watch them run and keep them up to date. Apps come from a GitHub repo or a GitLab project (built for you and redeployed on every push, with Compose when it has a Compose file), a folder you upload, a registry image, an image already on the host, a `docker run` command or Compose file you paste, or a template.

These pages are built into Gitberth too: click **?** in its top bar, or **Help** at the foot of its sidebar (see
[Get help in Gitberth](getting-started/first-steps.md#get-help-in-gitberth)). Their examples and screenshots come from a
demo server, `homelab` at `192.168.50.10`; yours show your own host's name and addresses.

![The Apps list: every container on the host with its status, address, ports, CPU and memory](images/apps-list.webp)

## Get started

| | |
|---|---|
| [Install Gitberth](getting-started/install.md) | Create the LXC on Proxmox, install Docker, start Gitberth and sign in; or run it on Podman. |
| [First steps](getting-started/first-steps.md) | A tour of the pages, getting help inside Gitberth, connecting GitHub, and your first app. |

## Add an app

| | |
|---|---|
| [Add an app](guides/add-an-app.md) | The New app page: its six sources and the three steps every app goes through. |
| [Deploy from GitHub or GitLab](guides/deploy-from-github.md) | Paste a repo URL; Gitberth works out how to build it and redeploys on every push. |
| [Deploy a folder](guides/deploy-a-folder.md) | Upload a folder, or a .zip or .tar.gz of one; Gitberth works out what it is and brings it up. |
| [Run a registry image](guides/run-a-registry-image.md) | Docker Hub, ghcr.io or your own registry. |
| [Use a local image](guides/use-a-local-image.md) | An image already on the host, with no pull. |
| [Paste a docker run or Compose file](guides/paste-docker-run-or-compose.md) | Bring an existing command, service or whole Compose file across as it is. |
| [Compose apps](guides/compose-apps.md) | A repo's `compose.yaml`, or a pasted one, deployed as one app with all its services. |
| [App templates](guides/templates.md) | About 40 popular self-hosted apps (Uptime Kuma, Vaultwarden, n8n, Nextcloud, Forgejo, Node-RED…) installed in one click with their database, secrets and domain. |
| [Move in from another host](guides/move-in.md) | Bring apps over from Vercel, Netlify, Heroku, Render, Railway or Fly.io, or from a repo's host files: their repos, build settings, variables, databases with their data, and domains. |

## Run your apps

| | |
|---|---|
| [Manage apps](guides/manage-apps.md) | The Apps list, an app's page, starting and stopping, changing settings, removing. |
| [Proxmox VE servers](guides/proxmox-servers.md) | A Proxmox server's containers in Apps, and apps deployed there, each in a container of its own with Gitberth's agent: their databases, previews and backups, and moving an app there and back with its data. |
| [Environment variables](guides/environment-variables.md) | Variables and secrets, and the ones Gitberth adds. |
| [Deploys and rollbacks](guides/deploys-and-rollbacks.md) | Automatic deploys from Git, the deploy log, and going back to an earlier build. |
| [Preview deployments](guides/previews.md) | A preview of every pull request or branch, variables for production or previews, and Promote. |
| [Environments that last](guides/environments.md) | Staging, qa and the like: a branch with its own address, variables and database that stays up, and Promote. |
| [Rolling releases](guides/rolling-releases.md) | A new version gets a share of the visitors first, then everyone, or rolls itself back when its errors go up. |
| [Databases](guides/databases.md) | A Postgres, MySQL, MariaDB or MongoDB database, a Redis or file storage of an app's own, its connection string set for it, and each preview's own. |
| [Image updates](guides/updates.md) | Checking for newer images, update policies, what happens when an update fails, and rolling one back. |
| [Scheduled jobs and restarts](guides/scheduled-jobs-and-restarts.md) | Commands on a schedule, and restarts on a timer. |
| [Functions in an api/ folder](guides/functions.md) | A site's `api/hello.js` answers at `/api/hello`, as on Vercel: Node.js, TypeScript and Python functions beside its files. |
| [Deploy hooks](guides/deploy-hooks.md) | Secret URLs that deploy an app when a CMS, a scheduled job or CI calls them. |
| [Terminal, files and config files](guides/terminal-and-files.md) | A shell in an app's container, its volumes' files, and files Gitberth mounts into it. |

## Networks and domains

| | |
|---|---|
| [Networking](guides/networking.md) | Ports, who can reach them, own LAN addresses and the Network page. |
| [Domains](guides/domains.md) | Public domains through a Cloudflare Tunnel, and protecting them with a sign-in. |
| [Password protection](guides/protection.md) | A password in front of an app's domains, share links that let someone in without it, and a bypass for scripts and CI. |
| [Firewall](guides/firewall.md) | Block countries and addresses, let your own through, and limit requests per visitor for an app's domains, at Cloudflare. |
| [Sites](guides/sites.md) | Drop a folder, get an address: as many sites as you like under one domain, with nothing to set up in Cloudflare for each. Each lasts as long as its time to live: a day, to begin with. |

## Watch your apps

| | |
|---|---|
| [Health and monitoring](guides/health-and-monitoring.md) | The Health page, CPU and memory charts, and health checks. |
| [App logs](guides/logs.md) | Every app's output kept through deploys and restarts, searched and downloaded, and sent to Loki, syslog or a URL. |
| [Uptime checks, the status page and the down page](guides/uptime-and-status-page.md) | Each app checked from outside, a public status page, and a clean page while an app can't be served. |
| [Notifications](guides/notifications.md) | A message by email, Discord, Slack, ntfy or webhook when a deploy fails, an app crashes or goes down. |
| [Analytics](guides/analytics.md) | Each app's and site's visitors, pages, referrers, countries, errors and response times, counted at Gitberth's edge, and an alert when errors jump after a deploy. |
| [Audit log](guides/audit-log.md) | Every change, who made it, from where and how it ended, Docker changes made outside Gitberth too; search, export and check it. |

## Connect other tools

| | |
|---|---|
| [GitHub integration](guides/github-integration.md) | Deploys reported on commits and pull requests, and deploys that start the moment you push. |
| [GitLab](guides/gitlab-integration.md) | Deploy from gitlab.com or your own GitLab: merge request previews, CI/CD variables, statuses, a comment on each merge request, and instant deploys. |
| [Git hosts](guides/git-hosts.md) | Deploy from Forgejo, Gitea, Bitbucket or any Git server over https or ssh: webhooks, statuses, repository variables and pull request previews where the host has them. |
| [The command line](guides/cli.md) | `gitberth` for Windows, macOS and Linux: put a folder up, pull an app's variables, read logs, promote, roll back. |
| [AI agents and the API](guides/ai-agents.md) | Let Claude Code, VS Code, Cursor, Claude Desktop or a script see and run your apps over MCP or HTTP, each with a token of its own. |
| [Guest passes](guides/guest-passes.md) | Gitberth from anywhere, for someone you give an address and a key: a random address under the sites' domain, open for 30 minutes to always, ended by three wrong keys. |

## Look after Gitberth

| | |
|---|---|
| [Users and roles](guides/users.md) | More than one person, each an Owner, Admin, Developer or Viewer; two-step sign-in, passkeys, and Google or GitHub sign-in. |
| [Backups and restore](guides/backups-and-restore.md) | Everything in one compressed, encrypted file, and moving Gitberth to a new machine with it. |
| [Updating Gitberth](guides/updating-gitberth.md) | Getting a new version, pinning one, and going back. |
| [Troubleshooting](guides/troubleshooting.md) | What a message means and what to do about it. |
| [FAQ](faq.md) | Short answers to common questions. |

## Reference

| | |
|---|---|
| [How Gitberth builds your project](reference/build-detection.md) | Every project type it recognises, and how each is built. |
| [Railpack builds](reference/railpack.md) | Railway's builder, for the projects Gitberth doesn't know and the apps set to it. |
| [App settings](reference/app-settings.md) | Every field on an app's Settings, Environment and Network tabs. |
| [Gitberth settings](reference/gitberth-settings.md) | The Settings page, section by section. |
| [Tools for AI agents and the HTTP API](reference/api.md) | Every tool an agent or script can call, the access it needs, and its arguments. |
| [Configuration](reference/configuration.md) | Gitberth's own environment variables, volume and port. |

## Concepts

| | |
|---|---|
| [Architecture](concepts/architecture.md) | The pieces and how they fit together. |
| [Engines](concepts/engines.md) | This host's Docker or Podman and the Proxmox servers: what each can do, Podman's differences, and Gitberth's agent. |
| [How deploys work](concepts/how-deploys-work.md) | What happens, step by step, during a deploy, an update and a settings change. |
| [Security](concepts/security.md) | Sign-in, secrets, the Docker socket, Proxmox servers and the agent, and putting Gitberth behind a domain. |
