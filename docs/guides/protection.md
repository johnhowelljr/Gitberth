# Password protection

Put a password in front of an app, its previews, or a site, with nothing to set up outside Gitberth. Visitors type it once, on a page at the app's own address, and stay signed in on that browser. A share link lets one person in without the password, and a bypass secret lets scripts and test runs through, the way Vercel's deployment protection works.

Password protection works on an app's domains, its previews' domains and its site name, which all go through [Gitberth's edge](networking.md#every-domain-goes-through-gitberths-edge). The app's LAN address isn't protected: your LAN is yours.

## Protect an app

1. Open the app's **Network** tab. The **Protection** card is under the **Domains** card.
2. Under **Protection**, choose **Password**.
3. Under **Applies to**, choose **Production and previews**, **Previews only** or **Production only**. An app that isn't deployed from a repo has no previews, so its password covers its domains.
4. Type a **Password** of at least 8 characters, and change **Signed in for (days)** if 30 days isn't right.
5. Click **Save protection**.

Gitberth's edge asks for the password from then on. A protected domain always goes through the edge, even when the app's **Through Gitberth's edge** switch is off, since that's where the password is asked for.

To change the password, type a new one in **New password** and click **Save protection**: every visitor signed in before has to type the new one. Leave the field empty to keep the password the app has. Choose **Off** and click **Save protection** to open the app to everyone again.

The other choice, **Cloudflare Access**, is the protection described in [Protect a domain](domains.md#protect-a-domain): Cloudflare emails visitors a one-time code. Choosing one turns the other off.

## What visitors see

A visitor without the cookie gets a small page at the address they asked for, with the app's name, a **Password** field and **Continue**, and nothing else about the app or Gitberth. The right password sets a cookie on that address and takes them on to the page they asked for. The cookie is HttpOnly, Secure on https, and signed with a key of Gitberth's own; it lasts the days you chose, or until the password changes.

A wrong password says **That isn't the password. Try again.** Each password counts as it's sent, before it's checked: after 10 in 15 minutes from one address, that address gets no more tries until the 15 minutes are over, and the page says how long to wait. The right password doesn't count. An IPv6 address counts by its first half (its /64), which one visitor usually has whole. The address is the visitor's as Cloudflare saw it when the request came through Gitberth's tunnel; anything else that reaches the edge (another container on Gitberth's network, say) counts as its own address, whatever it claims.

One app takes at most 30 passwords a minute from everyone together, and only part of Gitberth's password checks at once, so one app under attack doesn't hold up the others' pages. Past that, the page says **Too many people are entering a password right now. Wait a moment, then try again.**, and that try doesn't count.

Each domain asks once: a visitor signed in on the production domain types the password again on a preview's domain. A cookie works only on the address it was set on, so one taken from a preview's domain doesn't open production.

The app itself never sees what got the visitor past the password: the edge takes the `_gitberth_protection` cookie out of the request, and the bypass headers too, before the request reaches it. The app's own cookies reach it as before.

## Share links

A share link lets one person in without the password: whoever opens it gets the cookie, and lands on the same address without the token.

1. On the **Protection** card, under **Share links**, choose the address (when the app has several), how long the link lets anyone in (**1 day**, **7 days**, **30 days** or **Until revoked**), and click **Make a share link**.
2. Copy the link and send it.

The link looks like `https://inkwell.example.com/?_vercel_share=…`. `_vercel_share` is Vercel's name for it, so links made from Vercel habits work; `?_gitberth_share=` works too. A link opens only the address it was made for: one made for a preview's domain doesn't open production. The list shows who made each link, when, until when it lets anyone in, and when it was last used. The copy button copies a link again. **Revoke** stops a link at once, and signs out whoever came in with it.

## Bypass for automation

Scripts, monitors and test runs can't type a password. Give them the app's bypass secret instead:

1. On the **Protection** card, under **Bypass for automation**, click **Make a secret**. **Show** shows it, and the button next to it copies it.
2. Send it in the `x-vercel-protection-bypass` header (Vercel's name; `x-gitberth-protection-bypass` works too):

```sh
curl -H "x-vercel-protection-bypass: $SECRET" https://inkwell.example.com/api/health
```

Add `x-vercel-set-bypass-cookie: true` and the answer also sets the visitor's cookie, for a browser that goes on to other pages (Playwright's `extraHTTPHeaders`, say). Use `samesitenone` instead of `true` for a page shown in another site's frame. The secret is compared in constant time. **Make it again** replaces it: the old one stops working at once. Only the header works, not a query parameter.

## Pull requests from forks

A preview of a pull request from a fork runs someone else's code. With the password covering previews, its domain asks for the app's password too, but under a guard of its own: its cookies, share links and Gitberth's uptime pass open that preview only, never production or another preview. The bypass secret doesn't open it: many clients follow a redirect with the header still on, so a fork's code could send the secret on to a site of its own. A test run against a fork's preview uses the password, or a share link made for its address.

## Protect a site

A [site](sites.md) of files can have a password of its own: on the site's page, type it under **Password** and click **Set password**. **Change password** signs every visitor out; **Take it off** opens it again. A site name that goes to an app follows that app's protection instead.

## Through the API and agents

`get_app_protection` reads an app's protection: the mode, where it applies, the days, whether it has a bypass secret, and its share links. It never returns the password, the secret or a link's address. `set_app_protection`, `make_share_link`, `revoke_share_link`, `get_bypass_secret` and `make_bypass_secret` need an Admin token. See [the API reference](../reference/api.md).

## Good to know

- The password page lives at `/_gitberth/protection` on each protected address: an app's own page at that path isn't reached any more. Nothing else is open without the password.
- Gitberth checks every request it hasn't seen in the last few seconds; the edge keeps its answer briefly, so a busy site doesn't load Gitberth. While Gitberth restarts (an update, say), visitors it let in recently keep going; a new visitor gets **One moment** until it's back.
- If the edge can't ask for the password (Gitberth's edge isn't running, or a route of the app's in the tunnel sets something the edge can't carry), the domain isn't served at all until it can be: a protected domain is never served open. Its down page says nothing beyond its name. The Domains card's notes say why, and Gitberth tries again every 15 minutes.
- Gitberth's own [uptime check](uptime-and-status-page.md) gets past the password with a pass of its own, so it checks the app itself, not only the password page.
- Every change is in the [audit log](audit-log.md): protection turned on, off or changed, a share link made or revoked, and a bypass secret made again.
- A backup brings an app's protection back with it, but not its share links.
