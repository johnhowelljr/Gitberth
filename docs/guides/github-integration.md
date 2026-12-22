# GitHub integration

Gitberth can tell GitHub how each deploy went, the way Vercel does: a status on the commit it deployed, and for a preview of a pull request a comment on the pull request with the preview's address. With domains on, GitHub can also tell Gitberth about a push the moment it happens, so a deploy starts right away instead of at the next check. All of it uses the GitHub token in **Settings › GitHub access**, and none of it is ever the reason a deploy fails or waits. An app can also wait for the commit's own checks (your CI) before a new commit goes live: see [Wait for checks before going live](deploys-and-rollbacks.md#wait-for-checks-before-going-live).

## The token's permissions

A [fine-grained personal access token](https://github.com/settings/personal-access-tokens/new) on the repositories you deploy, with these **Repository permissions**:

| Permission | What Gitberth uses it for |
|---|---|
| **Contents: Read-only** | Cloning private repos and checking them for new commits. |
| **Variables: Read and write** | The repo variables apps keep their environment in (see [Environment variables](environment-variables.md)). |
| **Commit statuses: Read and write** | [Commit statuses](#commit-statuses). |
| **Pull requests: Read and write** | [Comments on pull requests](#comments-on-pull-requests). |
| **Webhooks: Read and write** | Adding Gitberth's webhook to each repo for [instant deploys](#instant-deploys). |
| **Checks: Read-only** | Only for an app that [waits for checks](deploys-and-rollbacks.md#wait-for-checks-before-going-live): reading the commit's check runs (GitHub Actions' jobs). It reads its commit statuses with **Commit statuses**, which read-only is enough for. |

A classic token needs the `repo` scope, and `admin:repo_hook` for the webhook. Gitberth never changes your code.

You can leave any of the last three out: when GitHub refuses one on a repo, **Settings › GitHub integration** says which permission is missing, in a banner like **Commit statuses aren't set on you/website** (for the webhook, in the list of repos), and Gitberth stops asking on that repo for an hour, or until you save a token again. The banner goes with that hour (so a repo you no longer deploy doesn't keep one), and comes back if GitHub refuses again on the repo's next deploy. Other repos carry on. Only a token GitHub refuses outright (expired, say) stops it everywhere: **Commit statuses aren't set: GitHub refused the token**. Deploys carry on either way. To add a permission, edit the token on GitHub (its permissions can change without a new token) and click **Replace token** with the same one, so Gitberth tries again at once.

## When the token expires

A fine-grained token has an expiry, which **Settings › GitHub access** shows next to the account it belongs to. Gitberth
asks GitHub about the token every 6 hours, and hears its expiry from every answer GitHub gives it. Three weeks before the
token expires, the dashboard and **Settings › GitHub access** get a banner (**The GitHub token expires in 3 weeks**) and
the expiry is highlighted with **renew it soon**; the banner comes again a week and a day before, and when it has
expired. When GitHub turns the token away (revoked on GitHub, say), and turns it away again when Gitberth checks it at
once, the banner says **GitHub refused the token** and the top bar has a pill until a new token is saved. Each of these
sends a notice too (see [Notifications](notifications.md)). **Check the token** asks GitHub at once. Make the new token at
[github.com/settings/personal-access-tokens](https://github.com/settings/personal-access-tokens) and save it with
**Replace token**: everything GitHub refused is tried again. See [Tokens and sign-ins](troubleshooting.md#tokens-and-sign-ins).

## Commit statuses

On by default (**Settings › GitHub integration › Commit statuses**). Each deploy that builds a commit marks it on GitHub, where it shows next to the commit, on the pull request and in branch protection:

| When | State | Text | Link |
|---|---|---|---|
| The commit is cloned and building | pending | **Building and deploying on Gitberth** | The deploy log |
| It's live | success | **Deploy is live at app.example.com** | The app: its main domain, else its LAN address |
| The build or the new version's checks failed | failure | **Deploy failed: see the deploy log on Gitberth**, or **The new version didn't pass its checks; the previous one still runs** | The deploy log |
| Cancelled, or Gitberth restarted during it | error | **Deploy cancelled**, or **Gitberth restarted during the deploy; it's tried again** | The deploy log |
| Skipped by the [build filters](deploys-and-rollbacks.md#skip-commits-that-dont-need-a-deploy), or its message | success | **Skipped: nothing the app builds from changed**, or **Skipped: the commit asked not to be deployed** | The deploy log |

Each app has its own status, named **Gitberth: website** (the app's name), because one repo can hold several apps; a preview's is **Gitberth preview: website**. The text never repeats the deploy's error, since anyone who can see the repo sees it: the deploy log has the details.

Only deploys that build a commit report one. Restarts and settings changes, which run the same commit again, don't. A
skipped commit gets only its success, never a pending status, so branch protection that requires Gitberth's status
still passes.

> **Note**
> The deploy log link goes to Gitberth's own page, at the address you last opened **Settings** at (for example `http://192.168.50.10:8080`). It works from your LAN. Open **Settings** once from another machine so Gitberth knows it.

## Comments on pull requests

On by default (**Settings › GitHub integration › Comments on pull requests**). A preview of a pull request (see [Previews](previews.md)) keeps one comment on the pull request, made with its first deploy and edited with each one after:

```text
Gitberth preview of website: Ready

| Preview | app-pr-12.example.com |
| Commit  | abc1234               |
| Updated | Nov 9, 2026 14:03 UTC |

Deploy log (on your network)
```

The state is **Building**, **Ready**, **Failed** or **Cancelled**. If someone deletes the comment, the next deploy makes a new one.
A skipped commit leaves the comment as it is: the preview still runs the commit it names.

## Instant deploys

Without them, Gitberth checks every repo for new commits every 30 seconds (**Settings › Deploys**). With them, GitHub sends a webhook to Gitberth on every push, pull request and deleted branch, and Gitberth looks at that repo right away. A deploy it starts that way shows **Push on GitHub** as its trigger. Polling keeps running too, every 10 minutes for a repo whose webhook works, so nothing is missed if a delivery is (see [How often Gitberth still checks](#how-often-gitberth-still-checks)).

GitHub has to reach Gitberth from the internet, so instant deploys need [domains](domains.md) turned on with a Cloudflare token.
GitLab's project hooks take the same way in, on the same host name (see [GitLab's instant deploys](gitlab-integration.md#instant-deploys)):

```mermaid
flowchart TD
    push["You push, or open a pull or merge request"] --> sends["GitHub or GitLab sends a webhook"]
    sends --> cf["Cloudflare, at hooks.example.com"]
    cf --> tunnel["The tunnel's cloudflared on the host"]
    tunnel --> path{"/hooks/github or /hooks/gitlab?"}
    path -->|"any other address"| nf["404"]
    path -->|"yes"| check{"Signature or secret token right?"}
    check -->|"no"| refused["401, then 429 after 10 in 10 minutes"]
    check -->|"yes"| repo{"A repo Gitberth deploys?"}
    repo -->|"no"| ignored["204: nothing happens"]
    repo -->|"yes"| look["202: Gitberth looks at the repo now"]
    look --> deploy["A new commit deploys: Push on GitHub or Push on GitLab"]
```

1. Go to **Settings › GitHub integration**.
2. Under **Instant deploys**, type a host name nothing else uses, like `hooks.example.com`, in **Host name for GitHub's webhooks**, and click **Turn on**.
   Gitberth routes **only** `https://hooks.example.com/hooks/github` to itself through the tunnel, `/hooks/gitlab` for [GitLab's project hooks](gitlab-integration.md#instant-deploys), and its [deploy hooks](deploy-hooks.md)' addresses (`/hooks/deploy/<token>`), adds the DNS record, and makes a secret for the webhook. Every other address on that host name answers 404, and it's never behind Cloudflare Access (GitHub can't sign in, and neither can a CMS calling a deploy hook).

   ![Settings, GitHub integration with domains on: commit statuses and pull request comments on, and instant deploys with hooks.example.com, the payload URL, content type, secret, events and the repos' webhooks](../images/settings-github-integration.webp)

3. Gitberth adds the webhook to every repo it deploys, and to new ones as you add them. The list under the section says, per repo, **Webhook added** or why not. When GitHub fails for a moment (it doesn't answer in time, can't be reached, or has an error of its own), the line ends with when Gitberth tries again: 15 seconds later, then after 30 seconds, 1, 2 and 5 minutes, then every 10 minutes. Those early tries are for that repo only. A webhook GitHub made although its answer never reached Gitberth is found then by its payload URL, so it's never added twice. When the token's rate limit is used up, Gitberth asks GitHub nothing more about webhooks until its next 10-minute look. Gitberth only ever changes its own webhook: the one it added to the repo, or one that has exactly its payload URL (one you added by hand, say). It remembers which one that is, so when you change the host name, that webhook moves to the new one right away. If it can't move it then (there's no token, GitHub refuses the token or the repo, or GitHub fails), Gitberth leaves that webhook on the old host name and forgets it was its own, since another Gitberth may take that name over, and adds a new one as soon as GitHub lets it; delete the old one on GitHub if you like. Any other webhook is left alone, even one on the same path or on a host name Gitberth had before (another Gitberth's, say), and so is its own once someone points it somewhere else. Once no app deploys a repo, Gitberth forgets which webhook there was its own: the webhook stays on the repo as it was, and another Gitberth may take it over in the meantime. If you deploy the repo again, Gitberth takes up the webhook that has exactly its payload URL, or adds a new one. An earlier host name you later give to an app as a domain is the app's from then on: its rules in the tunnel are never taken for Gitberth's.

Without **Webhooks: Read and write** on the token, add the webhook by hand on each repo, from the values the section shows: on GitHub, open the repo's **Settings › Webhooks › Add webhook** and fill in

| GitHub's field | Value |
|---|---|
| **Payload URL** | `https://hooks.example.com/hooks/github` (**Payload URL** in Gitberth, with a copy button) |
| **Content type** | `application/json` |
| **Secret** | The **Secret** Gitberth shows (**Show** reveals it, the copy button copies it) |
| **Which events** | **Let me select individual events**: **Pushes**, **Pull requests** and **Branch or tag deletion** |

GitHub sends a ping when the webhook is added; Gitberth answers it, and GitHub shows a green tick next to the delivery.

GitHub checks the host name's certificate, and Cloudflare's free one covers only names one level below your zone
(`hooks.example.com`, not `hooks.gitberth.example.com`). For a deeper name the section says **GitHub's webhooks can't
reach Gitberth at … yet**, until the zone has Total TLS or an advanced certificate: once a delivery from GitHub gets
through, Gitberth knows the certificate works and stops saying so.

### How often Gitberth still checks

While a repo's webhook works, Gitberth asks the repo for new commits every 10 minutes rather than at the interval in
**Settings › Deploys**: its pushes come in by the webhook, and the check is there in case one is lost. Every 10 minutes
Gitberth also looks at each repo's webhook on GitHub, and adds again one that was deleted or turned off there. A repo is
checked at the usual interval:

- for its webhook's first 10 minutes after Gitberth adds it or moves it to a new host name, until that look finds it there;
- while GitHub says the webhook's last delivery failed (no answer, or an error);
- once a check finds a commit no delivery told Gitberth about, until a delivery about that repo comes;
- while Gitberth can't look at the webhooks (no token, domains off, or GitHub refusing the token).

Saving **Settings › Deploys** or a token checks every repo at once either way, and a repo whose apps change (one added,
started, set to deploy on push, or moved to another branch) is checked at the next pass.

### How deliveries are checked

Every delivery is signed by GitHub with the secret (`X-Hub-Signature-256`), and Gitberth checks the signature before it reads anything else. One with a wrong signature gets `401` and nothing happens; after 10 wrong ones in 10 minutes from the same address, that address's wrong ones get `429` until the 10 minutes are up. A delivery with the right signature always gets through, even from an address that sent wrong ones (GitHub's addresses carry everyone's webhooks). A delivery larger than 1 MB is refused (3 MB for one sent as `application/x-www-form-urlencoded`, whose encoding makes the same push about three times larger). A delivery never deploys by itself: it only makes Gitberth look at the repo now, with the same rules as polling (a commit that already failed isn't retried in a loop, a rollback isn't undone).

| Gitberth answers | When |
|---|---|
| `200` | GitHub's ping. |
| `202` | A push, pull request or deleted branch in a repo Gitberth deploys: it looks now. |
| `204` | Any other event, or a repo Gitberth doesn't deploy. |
| `401` | A wrong or missing signature. |
| `429` | Another wrong signature from an address that sent 10 in 10 minutes. |
| `405` | Anything but a `POST`. The host only ever answers with a status code, never with Gitberth's pages. |

To stop, click **Turn off** next to the host name. Gitberth takes the route out of your tunnel and the DNS record it added, and goes back to checking every 30 seconds. Deploy hooks then work on your network only. The webhooks stay on your repos (their deliveries fail); delete them on GitHub if you like. Gitberth forgets which ones were its own, since another Gitberth may take over that host name and them meanwhile: turned on again with the same host name, Gitberth takes up the webhooks that have exactly its payload URL; with another host name, it adds new ones and leaves the old ones as they are.

## Related

- [Deploy hooks](deploy-hooks.md)
- [Previews](previews.md)
- [Deploy from GitHub](deploy-from-github.md)
- [Domains](domains.md)
- [Gitberth's settings](../reference/gitberth-settings.md#github-integration)
