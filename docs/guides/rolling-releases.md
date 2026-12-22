# Rolling releases

With rolling releases on, a new version of an app doesn't go live for everyone at once. It gets a share of the app's
visitors first, say 10% for 5 minutes, while the version that runs now keeps the rest. Then it gets everyone, or it's
rolled back: by you, or by itself when its server errors go up. Vercel calls this the same.

```mermaid
flowchart TD
    build["A new version is built<br/>and passes its checks"] --> share["It gets 10% of the visitors<br/>for 5 minutes"]
    share -->|"its errors stay low"| all["Everyone goes to it,<br/>and the old version goes"]
    share -->|"its errors go up,<br/>or Roll back"| back["Everyone goes back to the old<br/>version, and the new one goes"]
```

It works on the app's domains: Gitberth's edge, which every domain goes through, sends each visitor to one version or the
other and counts each version's answers apart.

## Turn it on

1. Open the app and click the **Settings** tab.
2. In **Source**, under **Rolling releases**, pick:

| Choice | What happens |
|---|---|
| **Off** | A new version goes live for everyone at once, once it passes its checks. |
| **Automatic** | Each stage gives the new version its share of the visitors for its minutes, then the next stage, then everyone. |
| **By hand** | Each stage waits for **Advance** on the deploy's page, however long it lasts. Then the next, then everyone. |

3. Under **Stages**, write each stage as `percent:minutes`, with a comma between them: `10:5` is 10% of the visitors for
   5 minutes, `10:5, 50:10` is 10% for 5 minutes, then 50% for 10 minutes. Up to 4 stages, each with a bigger share than
   the one before, from 1% to 99%. After the last one, everyone goes to the new version. With **By hand** the minutes
   aren't used.
4. Leave **Roll back by itself** on, or turn it off to roll back only by hand.
5. Click **Review and apply**. Nothing restarts: the setting is for the next deploys.

The default is one stage: 10% for 5 minutes, then everyone, rolled back by itself when errors go up.

## Which apps can roll out

The new version has to run next to the old one for a while, so rolling releases need what the swap without downtime
needs (see [Downtime](deploys-and-rollbacks.md#downtime)), and the edge:

- an app Gitberth builds, from a repository or an uploaded folder, in production (a preview or an environment goes live
  at once);
- one container, not a [Compose app](compose-apps.md), on this host, not on a [server](proxmox-servers.md);
- no volume: two copies writing the same files at once isn't safe;
- a web port that isn't **Internal**;
- a domain, which goes through Gitberth's edge (the Domains card's **Through Gitberth's edge**, on unless you turned it
  off).

When the app can't roll out, the setting says why. A deploy that would have rolled out goes live for everyone at once
then, and its log says why: `This deploy goes live for everyone at once, not as a rolling release: …`.

## Which deploys roll out

The deploys that bring a new version: a push (or a commit Gitberth found), **Deploy** by hand, a deploy hook, a promoted
preview or environment, a new upload, a rebuild for a new base image, and the retry of a failed build. These go live for
everyone at once, as before: **Roll back** to an earlier deploy, **Start**, a scheduled restart, a settings change, and
Gitberth bringing an app back.

## What happens during a release

1. The new version is built, then started next to the running one, and checked as always: it has to stay up and answer
   its health URL, if it has one. One that fails never gets a visitor.
2. The deploy's status becomes **Rolling out**, and the edge sends the first stage's share of the visitors to it.
3. When the stage's time is up (or you click **Advance**), the next stage's share goes to it.
4. After the last stage, everyone goes to it: the old version stops, and the deploy ends as **Succeeded**.

If it's rolled back instead, everyone goes back to the running version, the new one is removed, and the deploy ends as
**Rolled back**, with both versions' numbers in its error.

### Each visitor stays on one version

The edge gives each visitor a number from 0 to 99, and the visitors whose number is below the stage's share go to the new
version. The number comes from a hash of the visitor's address and browser, and the edge keeps it in a cookie of its own,
`gb_rollout`, for a day, so a visitor stays on one version even when their address changes. As the share grows, the
visitors on the new version stay there, and only some of the others move to it. A visitor that keeps no cookies (a script
with `curl`, say) still lands on the same version each time from the same address and browser.

The cookie is only set during a release, only on that app's domains. It holds the number and nothing else.

### What's counted

The edge counts each version's requests and its server errors (answers 500 to 599), from the moment the release begins.
That's counted even when the app's [analytics](analytics.md) are off: then only the version and the status of each
request are written, for the release.

## Roll back by itself

With **Roll back by itself** on, the release rolls back as soon as all of these hold, counted from the start of the
release:

- the new version has had at least **20** requests,
- at least **5** of them were server errors (500 to 599),
- that's at least **5%** of its requests,
- and at least **3 times** the running version's share of server errors over the same time. A running version with no
  requests counts as one with none.

Fewer requests say too little, so a release on an app with few visitors goes on by its stages. A 4xx answer (a page that
isn't there, a refused sign-in) never counts as an error.

## Watch a release and step in

Open the deploy (the app's **Activity** tab, or the link in the banner on the app's page). Above the log, **Rolling
release** shows:

- the stages, with the one under way, and when the next step comes (or that it waits for **Advance**);
- each version's share of the requests so far, its requests and its server errors;
- **Advance to 50%** (or **Send everyone**, at the last stage), which starts the next stage now;
- **Roll back**, which sends everyone back to the running version and removes the new one.

The app's own page says that a release is under way, with its stage and both versions' error rates, and **Open the
deploy**.

When a release is rolled back, [notifications](notifications.md) say so, under **A deploy fails**:
`shop: its rolling release was rolled back`, with the numbers.

## While a release is under way

- **Stop** rolls it back first: everyone goes back to the running version, the new one is removed, and then the app
  stops. The deploy ends as **Cancelled**.
- **Restart** is refused until the release ends (advance it or roll it back first): only one of the two versions would
  restart.
- `cancel_deploy` (the API's Cancel) rolls it back too, and the deploy ends as **Cancelled**. Changes that recreate the
  app's container (a settings change, a port change) wait until the release ends, and so does the next deploy: a push
  during a release deploys once it's over.
- Other apps on Gitberth's network reach the app by its name on the running version until everyone goes to the new one.
  Visitors on the app's LAN port reach the running version too: only the domains are split.
- If Gitberth restarts or is updated during a release, both versions keep running and the edge keeps splitting the
  visitors. Once Gitberth is back, the release goes on where it was, and the time of its stage kept running meanwhile. If
  the new version stopped in between, it's rolled back.

## For agents and scripts

With an [API token](ai-agents.md):

- `update_app_settings` sets `rolling_releases` (`off`, `automatic` or `by_hand`), `rollout_stages` (`10:5, 50:10`) and
  `rollout_auto_rollback`; `get_app` shows them.
- `get_deployment` shows a release under way (its stage, its share, both versions' counts) or how it ended.
- `advance_rollout` and `roll_back_rollout` do what **Advance** and **Roll back** do (an Operate token). See
  [the API reference](../reference/api.md#advance_rollout).

## Limits

- Only the app's domains are split. Requests to its LAN port, and from other apps on Gitberth's network, go to the running
  version until everyone goes to the new one.
- A release needs the app's domains to go through the edge as it starts. If the edge holds an app's domains straight to it
  (see [Networking](networking.md)), its deploys go live at once until they go through it again.
- The rule looks at the whole release so far, not a window: a new version that starts failing late in a long release is
  rolled back once its errors outweigh the good answers enough.
- While a release is under way, other changes to the app's container wait for it, and Restart is refused. With **By hand**
  that lasts until you advance it or roll it back.
- A cache in front of the edge (Cloudflare's, if you set it to cache pages) can serve one version's page to a visitor of
  the other.

## Related

- [Deploys and rollbacks](deploys-and-rollbacks.md)
- [Analytics](analytics.md)
- [Domains](domains.md)
- [How deploys work](../concepts/how-deploys-work.md)
