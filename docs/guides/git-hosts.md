# Git hosts

Gitberth deploys from any Git repository, not only GitHub and GitLab. Paste a repository's URL in **New app** and it's
built and deployed like any other Git app: every new commit on its branch deploys by itself, its branches (and pull
requests, where the host has them) get [previews](previews.md), and [deploy hooks](deploy-hooks.md) work as everywhere.

| Host | What Gitberth does there |
|---|---|
| **Forgejo** and **Gitea** (your own instances, as many as you like) | Clones with the instance's token, adds its webhook (a push deploys at once), sets commit statuses, previews pull requests and keeps a comment on each, and gives apps the repository's Actions variables. |
| **Bitbucket** (bitbucket.org) | The same, with an API token or an app password: build statuses on commits, previews of pull requests (from forks too, when the app allows them), a comment on each, and the repository variables. |
| **Any other Git server**, over https or ssh | Clones with the server's user name and password, or with an SSH key pair Gitberth makes; a push deploys at once through a post-receive hook, and `git ls-remote` checks for new commits every 30 seconds; previews branches. |

A public repository needs nothing: paste its URL and Gitberth clones it without a sign-in. Everything else is set in
**Settings › Git hosts**, which keeps each token and password encrypted and never shows it again.

## Set up a host

Go to **Settings › Git hosts** and click **Add a host**. Pick what it is, fill in its fields and save. Every change is
in the [audit log](audit-log.md), without the secret.

### Forgejo and Gitea

1. **Address**: the instance's address, like `https://git.example.com`, with the path it's served under if it has one
   (`https://example.com/git`). A plain `http://` address on your network works too.
2. **Access token**: make one in the instance's **Settings › Applications › Access tokens**. Give it **read** and **write**
   on **repository** (to clone, set statuses, comment and add webhooks) and **read** on **user** (so Gitberth can say whose
   it is). Without a token, public repositories still deploy, and the instance hears nothing from Gitberth.
3. **Check and save**. Gitberth asks the instance what it is and who the token is first, and refuses a token it refuses.

The list says which one it is (**Forgejo 9.0.3** or **Gitea 1.22.3**, as the instance's version answer says), and
whose the token is. Add as many instances as you like.

A saved token only goes to the address it was saved for. When you change an instance's address, enter its token again.

### Bitbucket

1. **User name or email**: your Atlassian account's email for an **API token**, or your Bitbucket user name for an **app
   password**.
2. **API token or app password**: make it in Bitbucket's personal settings. It needs **read** on repositories and pull
   requests, and **write** on them, and on webhooks, for statuses, comments and instant deploys.
3. **Check and save**. Bitbucket is asked who the credentials are, and ones it refuses aren't saved.

There's one Bitbucket: adding it again changes the one that's there.

### Any other Git server

1. **Server**: its host name, like `git.example.com` (or paste a URL on it). Its credentials are for every repository on
   that server.
2. For https: a **user name** and a **password or token**. Leave them empty for a server that needs none.
3. For ssh: save, then **Make an SSH key** in its panel (see [SSH keys and host keys](#ssh-keys-and-host-keys)).
4. For instant deploys: put the script from its panel in each repository (see
   [A Git server's own webhook](#a-git-servers-own-webhook)).

A saved password only goes to the server it was saved for. When you change a server's name, enter its password again,
or forget it.

## SSH keys and host keys

For an ssh URL (`git@git.example.com:team/web.git` or `ssh://git@git.example.com:2222/team/web.git`), Gitberth signs in
with a key pair it makes for the server: **Make an SSH key** shows its public key, with a copy button. Add it to each
repository as a **deploy key** (read access is enough), or to the account Gitberth signs in as. The private key stays
encrypted in Gitberth and is never shown. **Make a new key** replaces it: the old one stops working.

The first time Gitberth connects to the server, it **pins** the server's host key, and from then on it refuses to
connect when the server shows another key, of the same type or another, so nobody can pretend to be your server. A server
on two ports has a key pinned for each. **Pinned host keys** shows each one with its fingerprint. When you change the
server's key on purpose, **Forget** the old one: the next connection pins the new one.

## Test a host

**Test** asks a Forgejo or Gitea instance what it is and who the token is, and asks Bitbucket who the credentials are.
A plain Git server has no API to ask, so its **Test** lists a repository's branches with its credentials (Gitberth fills
in one of your apps' repositories on that server, if there is one). Over ssh, that first connection pins the host key.

## A repository's URL

New app takes any of these:

```text
https://git.example.com/team/web
https://git.example.com/team/web/src/branch/main/site
git@git.example.com:team/web.git
https://bitbucket.org/team/web
https://bitbucket.org/team/web/src/main/site
git@bitbucket.org:team/web.git
https://git.example.com/srv/git/web.git
ssh://git@git.example.com:2222/srv/git/web.git
```

A URL on github.com is GitHub's, one on Gitberth's GitLab is GitLab's, one on a Forgejo or Gitea instance in Settings
is that instance's, and one on bitbucket.org is Bitbucket's. Anything else is plain Git, cloned with that server's
credentials if it has any. A link to a branch and a folder (Forgejo's `/src/branch/<branch>/<folder>`, Bitbucket's
`/src/<branch>/<folder>`) fills in the branch and the subfolder. Never put a password in a URL: Gitberth refuses it, and
asks for it in **Settings › Git hosts** instead.

When a host has a token, **Browse** next to **Check** lists the repositories it can see: click one to check it.

## What works on each host

| | Forgejo and Gitea | Bitbucket | Any other Git server |
|---|---|---|---|
| Deploy on push | Webhook, and `git ls-remote` every 10 minutes while it works (every 30 seconds without it) | Webhook, and `git ls-remote` every 10 minutes while it works (every 30 seconds without it) | Its own webhook from a post-receive hook, and `git ls-remote` every 30 seconds |
| Previews | Pull requests (from forks too, when the app allows them) and branches | Pull requests (from forks too, when the app allows them) and branches | Branches |
| Commit statuses | Yes | Build statuses | No: it has no API |
| Comment on a pull request | Yes | Yes | No: it has no API |
| [Wait for checks](deploys-and-rollbacks.md#wait-for-checks-before-going-live) | The commit's statuses (Actions sets one for each job); a **warning** passes | The commit's build statuses (Pipelines sets them); **STOPPED** fails | No: it has no API |
| [Build filters](deploys-and-rollbacks.md#skip-commits-that-dont-need-a-deploy) | Yes, comparing the commits with git | Yes | Yes |
| [Repository variables](#variables-kept-with-the-repository) | Actions variables (secrets can't be read) | Repository variables (secured ones can't be read) | No: set them on the app's Environment tab |
| Vercel's `VERCEL_GIT_PROVIDER` | `forgejo` or `gitea` | `bitbucket` | `git` |

## Pull requests from forks

A pull request from a fork gets a preview only while the app's **Also pull requests from forks** is on, and its code
runs without the app's added capabilities, security options, sysctls and GPUs, and without its secrets unless the app
gives them (see [Forks and secrets](previews.md#forks-and-secrets)).

On Forgejo and Gitea, anyone who can read a repository can open a pull request without a fork, by pushing for review
(`git push origin HEAD:refs/for/main/my-topic`). Gitberth counts a pull request as the repository's own only when it
comes from one of the repository's branches. Any other is previewed as a fork's is.

Bitbucket keeps a fork's commits in the fork only, and no ref for a pull request. So a preview of a pull request from a
fork reads its branch from the fork, with Bitbucket's sign-in, and its deploys fetch it from there:

- The sign-in must be able to read the fork. A fork it can't read gets no preview, and Gitberth's log says why once;
  Gitberth tries it again every 5 minutes.
- A fork is read again only when its pull request names a new commit, and one look reads 8 forks at most, so many pull
  requests from forks never hold up Gitberth's checks of other apps. The rest are read at the next checks (every 30
  seconds by default), the longest waiting first.
- Its commit is the fork's, so it gets no build status; its comment on the pull request is kept up to date as usual.
- **Promote** isn't offered for it: production builds from its own repository only, so merge the pull request instead.
- The **Fork** tag on the **Previews** tab names the fork.

A preview of a pull request from the repository's own branch fetches that branch from the repository.

## Variables kept with the repository

An app from Forgejo, Gitea or Bitbucket gets the variables kept with its repository, as an app from GitHub gets the
repo's [GitHub variables](environment-variables.md#variables-kept-in-github): every app from the repository, at build
time and when it runs, with the app's own value of a name winning. The **Stored in Forgejo** (or **Gitea**, or
**Bitbucket**) card on the app's **Environment** tab lists them. Add or change one with **Save to Forgejo**, and delete
one with its bin; **Open in Forgejo** opens the repository's variables page.

| | Forgejo and Gitea | Bitbucket |
|---|---|---|
| Where they're kept | **Settings › Actions › Variables** | **Repository settings › Pipelines › Repository variables** |
| Names | Letters, digits and underscores, not starting with a digit, `GITEA_` or `GITHUB_`, and not `CI`. Kept in capitals. | Letters, digits and underscores, not starting with a digit or `BITBUCKET_`. |
| The token needs | **read** on **repository** to read them and **write** to change them, and to be the repository owner's: Forgejo and Gitea let no one else read them. | The **pipelines** permissions: read to read them, and write with admin rights on the repository to change them. |
| What no one can read | Actions **secrets**: the card lists their names. | **Secured** variables: the card lists them. |

Neither host gives a secret's value out, to Gitberth or anyone, so no app gets one: each deploy's log names the ones it
couldn't use. Keep each such secret on the app's **Environment** tab, marked **Secret**. **Save to Bitbucket** saves a
plain variable; one that's secured there is left as it is, and Gitberth says so (delete it first).

When the host can't be read, a deploy uses the copy Gitberth kept from its last read, as for GitHub, and its log says so.
A plain Git server keeps no variables: set them on the app's **Environment** tab.

## Instant deploys

Forgejo's, Gitea's and Bitbucket's webhooks use the host name for webhooks in **Settings › GitHub integration › Instant
deploys** (which needs [domains](domains.md)), next to GitHub's and GitLab's: `https://hooks.example.com/hooks/gitea/<id>`
for each Forgejo or Gitea instance (its panel shows the URL), and `https://hooks.example.com/hooks/bitbucket`. Gitberth
adds its webhook to every repository it deploys there, each with a secret of its own, and lists each repository's
webhook in the host's panel. As with GitLab, it only ever changes its own webhook, and removes a second copy of it should
one appear.

Every delivery is signed with its repository's secret (HMAC-SHA256 of the body), and Gitberth checks the signature in
fixed time against the secret of the repository the delivery names. So whoever can read one repository's webhook can't
sign deliveries for another. A wrong or missing signature gets `401`, and after 10 in 10 minutes from one address `429`;
a delivery over 1 MB gets `413`. A push or a pull request on a repository Gitberth deploys gets `202` and makes Gitberth
look at it at once (the deploy shows **Push on Forgejo**, or **Push on Bitbucket**); anything else gets `204`. Polling
carries on as well, every 10 minutes for a repository whose webhook works, as with
[GitHub](github-integration.md#how-often-gitberth-still-checks), so nothing is missed if a delivery is. Forgejo, Gitea and
Bitbucket don't say when deliveries fail, so a push Gitberth finds without a delivery is what puts a repository back on
the usual interval, until its webhook delivers again.

The repositories' secrets are made from a key of the host's that no webhook ever carried, so a secret read off an older
webhook can't make them.

A webhook Gitberth added before each repository had a secret of its own (with one secret for the host) is moved over by
itself: the next time Gitberth looks at its webhooks, it gives each one its repository's secret, and the audit log says
so. Until then, the host's one secret still counts for that webhook alone. Once no webhook has it, Gitberth forgets it.

### A Git server's own webhook

A plain Git server has no webhooks, but its repositories can tell Gitberth about a push themselves. Each Git server in
**Settings › Git hosts** has a webhook URL of its own:

1. Open the server's panel (**Change**) and find **Instant deploys**.
2. Copy the **hooks/post-receive** script.
3. On the server, save it as `hooks/post-receive` in each repository Gitberth deploys (for a bare repository,
   `/srv/git/team/web.git/hooks/post-receive`), and make it executable (`chmod +x`). Where a repository has a
   post-receive hook already, call the script from it.

After each push, the script sends Gitberth the repository's folder on the server, in the background, so a push never
waits for Gitberth or fails because of it. Gitberth looks at once at the apps' repositories on that server whose path
the folder ends with (`/srv/git/team/web.git` is `git@git.example.com:team/web.git`), or at all of them when none
matches. The deploy shows **Push on git.example.com**.

- **On your network** is the URL at Gitberth's own address. With a host name for webhooks (**GitHub integration ›
  Instant deploys**), **From the internet** is the same URL through your tunnel, and the script tries the one on your
  network first.
- The URL's last part is the server's key, checked in fixed time: a wrong one gets `401`, and after 10 in 10 minutes from
  one address `429`. **Make a new URL** makes a new key, and the old URL stops working at once.
- Polling carries on as well, so a push is never missed.

A Git server has no API, so Gitberth can't set commit statuses or comment on it. Those need Forgejo, Gitea, Bitbucket,
GitHub or GitLab.

## Commit statuses and comments

Each Forgejo, Gitea or Bitbucket host has its own two switches in its panel, both on by default: **Commit statuses**
(pending while a deploy builds, then success with the app's address, or failure with a link to the deploy log; on
Bitbucket a build status) and **Comments on pull requests** (one comment per preview, kept up to date, as on GitHub).
Bitbucket needs a link with each build status, so it's set once Gitberth knows its own address (open Gitberth's pages
from another machine once). When the host refuses one on a repository, the host's panel says what's missing, and
Gitberth stops asking on that repository for an hour.

## When a token stops working

Gitberth checks each Forgejo, Gitea and Bitbucket token every 6 hours, and at once when a host turns it away. Neither says
when a token expires, so it's the refusal that's told: on the dashboard, in **Settings › Git hosts**, in a
[notification](notifications.md) and in the audit log. Save a new token in the host's panel. A plain Git server has no
API to ask: a password it refuses shows in the deploy's log, with what to do.

## Backups and restores

Apps on every host are saved and restored like any other. A host's settings and secrets are in Gitberth's own data, so
a whole restore brings them back. An app restored into another Gitberth keeps its repository's address: a public one
deploys at once, and a private one needs its host added in **Settings › Git hosts** there (the deploy says so).

## AI agents and the API

`create_app` takes any repository's URL. `list_git_hosts` lists the hosts in Settings (never a secret), and `get_app`
says each app's `git.host` (`github`, `gitlab`, `forgejo`, `gitea`, `bitbucket` or `git`). `set_preview_settings` turns
previews of forks and their secrets on or off (`forks`, `fork_secrets`). See [the API](../reference/api.md).

## Related

- [GitHub integration](github-integration.md)
- [GitLab](gitlab-integration.md)
- [Previews](previews.md)
- [Gitberth's settings](../reference/gitberth-settings.md#git-hosts)
