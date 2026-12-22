# Users and roles

More than one person can sign in to Gitberth, each with a user name and password of their own and a role that says what
they may do. Everything each person does is in the [audit log](audit-log.md) under their name, and so is everything
their API tokens do.

The first user is the one Gitberth made at its first start: an **Owner** called `admin`, with the password from
`GITBERTH_ADMIN_PASSWORD` (or the one Gitberth wrote to `/data/initial-admin-password`). A Gitberth from before users
keeps its admin that way: same name, same password, still signed in, and its API tokens are the admin's.

## Roles

| Role | What it may do |
| --- | --- |
| **Owner** | Everything: people, Gitberth's own settings, access to the host, and restoring a whole backup. |
| **Admin** | Everything but managing Owners (an Admin can't make, change, reset or remove an Owner) and restoring a whole backup. An Admin can give apps access to the host, and so take over the host and Gitberth: give Admin only to people you'd trust with the server. |
| **Developer** | Apps: deploy, restart, start, stop and roll back; change their settings, variables and domains; add databases, previews and environments; read logs; open the terminal and files. No access to the host (see below), no Gitberth settings (the Settings page), no people, no save and restore, and no one else's API tokens. |
| **Viewer** | Reads everything but secrets: apps, logs, deploys, domains, uptime, the audit log. Changes nothing. An app's page shows them its Overview, Network, Logs, Analytics and Activity, never its Environment (variables), Settings (editors, deploy hooks' addresses), Terminal or Files tabs. |

One place in Gitberth decides what each role may do, and every page, button, endpoint, agent tool and API token asks
it. What a role may not do is shown, never pressed: a Viewer sees an app's **Deploy** button greyed out, and hovering it
says why. A page a role doesn't open (Settings, for a Developer) says so in plain words instead. A change of someone's
role counts at their next click.

A [guest pass](guest-passes.md) keeps the rights it always had but these: people, API tokens, guest passes, an account of
its own and access to the host (each would outlast the pass).

## Access to the host

An app's container can be given more of the host than its own: a host folder (Docker's socket, `/`, Gitberth's data
folder, or any other), a volume that a container with such access uses too (Gitberth's own data volume is one), privileged
mode, a device, GPUs, a capability beyond Docker's default ones, the host's network or another container's, the host's
processes, IPC or user namespace, a security option other than `no-new-privileges`, or a kernel setting (sysctl). Whoever
has any of these can take over the host, and Gitberth with it (Docker's socket lets them run anything as root, a host
folder lets them read its keys or write its startup files), so only **Owners and Admins** give them. Every host folder
counts, read-only ones too: there's no list of safe ones. Gitberth's own mounts of an app's config files and a Compose
app's own folders don't count.

Owners and Admins only, then:

- giving an app any of that access: in its Settings tab, in New app (an image, `docker run`, a Compose file, a template),
  through Move in, the API and the agent tools. A Compose app's deploy started by a Developer (making it, Deploy, an
  upload) gets no more of the host than the release that runs has, as a push's doesn't; an Owner or Admin presses
  **Deploy** for the rest;
- in an app that has any of it (an Admin gave it, or it was made outside Gitberth): opening its terminal or its files,
  changing what runs in it (its image, command, variables, volumes, health check, labels, how it's built, its Compose
  file), its config files, its scheduled commands, its release command, and uploading a new version of it. Its limits,
  restart policy, ports, logging and how it's stopped stay a Developer's to change, and so do deploy, restart, start and
  stop;
- restoring picked apps from a backup, which can bring back their access to the host and a host folder's files;
- giving an app's previews and environments its capabilities beyond Docker's own, security options, sysctls and GPUs
  (**Previews and environments get extra permissions**, off unless an Owner or Admin turns it on), since the code on any
  branch that gets one runs with them. See [Extra permissions](previews.md#extra-permissions).

Restoring a **whole backup** is an Owner's alone: it brings back the backup's people and their API tokens in place of
this Gitberth's.

## Invite someone

1. Open **Settings › Users** (Owners and Admins).
2. Under **Invite someone**, choose the **Role**. Optionally, say **Who it's for** (a name or email address), so the list
   of open links says whose each one is.
3. Click **Create invitation link**.

Gitberth shows the link once, with a copy button: it keeps only a hash of it. Send it yourself; Gitberth sends no email.
The link works once, for 24 hours. Whoever opens it picks a user name (letters, digits, dots, dashes and underscores) and
a password of at least 10 characters, with a display name and an email if they like, and is signed in at once.

Links not used yet are listed under the form, each with **Take back**, which ends it.

A link counts only while the person who made it may still make it: it lets no one in once they've been removed or their
role no longer manages people, and an Admin's reset link for someone who has been made an Owner since doesn't work (an
Admin can't reset an Owner's password). Removing someone, or changing their role, takes back the open links they made and
the reset links for them; the list says so, and so does the audit log.

## Change a role

In **Settings › Users**, pick the new role in the person's row. It counts at once: their next click is asked of the new
role, and their API tokens are bounded by it. A terminal they have open in an app closes when the new role has no terminal
(Viewers), or no access to the host for an app that reaches it. Nobody changes their own role, an Admin changes no Owner and makes no one
an Owner, and the last Owner stays an Owner until there's another.

## A forgotten password

In **Settings › Users**, click **Reset password** in the person's row. Gitberth shows a one-time link, valid 24 hours, at
which they pick a new password; every browser of theirs signed in before is signed out when they do. Their passkeys and linked Google
and GitHub accounts go with the old password, so someone who took the account and added their own can't sign in with
those either; the person adds them again on their account page.

Someone who can run a command in Gitberth's container can also give any user a new password:

```sh
docker exec gitberth dotnet Gitberth.dll --reset-password dana
```

Without a name, it's the first Owner's (`--reset-admin-password` from before users still does the same). It prints the
new password once; the running Gitberth takes it in within seconds and signs every browser of that user out. Their
passkeys and linked Google and GitHub accounts go too, as with a reset link. Add
`--two-step-off` after the name to turn their [two-step sign-in](#two-step-sign-in) off too, for someone who lost their
phone and their recovery codes:

```sh
docker exec gitberth dotnet Gitberth.dll --reset-password dana --two-step-off
```

## Remove someone

In **Settings › Users**, click **Remove** in the person's row and confirm. Their sign-ins end at once (an open page goes
to the sign-in page within seconds), and their API tokens go with them. Terminals they have open close, and the open links they made, or
for them, are taken back. The audit log keeps what they did. Nobody
removes themselves or the last Owner, and an Admin removes no Owner.

## Your account

Everyone has **Your account**, in the account menu at the top right (and, for Developers and Viewers, in the sidebar):

- **Display name** and **Email**: how the pages name you, and how the others know who you are.
- **Password**: changing it signs every other browser of yours out, and nobody else's, and closes the terminals you had
  open there.
- **Two-step sign-in**, **Passkeys**, and **Google and GitHub**: your other ways to sign in, below.
- **AI agents and API**: your own API tokens.

## Two-step sign-in

With two-step sign-in, a password alone doesn't sign anyone in as you: after it, the sign-in page asks for the six-digit
code an authenticator app on your phone shows (Google Authenticator, Microsoft Authenticator, 1Password and the like).

1. On **Your account**, under **Two-step sign-in**, click **Set up two-step sign-in**.
2. Scan the QR code with the app, or type the key shown under it into the app. Gitberth draws the code itself: the key
   goes to no other site.
3. Type the code the app shows and click **Turn on**.
4. Save the ten **recovery codes** shown: each signs you in once in place of a code, if you lose your phone. They aren't
   shown again; Gitberth keeps only a hash of each.

From then on, the sign-in page asks for a code after your password (and after Google or GitHub). A code signs in once:
the same code isn't taken twice. Wrong codes count toward the lock-out as wrong passwords do: five in a row lock your
user name out from that address for 15 minutes (an IPv6 address with the rest of its /64). Each try is counted before
it's checked, and a sign-in's codes are checked one at a time, so codes or passwords sent all at once get no more tries
than ones sent one after another. A sign-in with a recovery code takes you to your account page, which
says how many you have left. With a code from the app you can make ten **New recovery codes** (the old ones stop
working) or **Turn off** two-step sign-in.

Lost your phone and your recovery codes? An Owner or Admin clicks **Reset two-step** in your row in **Settings › Users**
(an Admin can't reset an Owner's), and you sign in with your password alone, then set it up again. Or someone who can run
a command in Gitberth's container adds `--two-step-off` to the [password reset](#a-forgotten-password).

An Owner can require it of everyone: **Settings › Sign-in › Require two-step sign-in**. Whoever hasn't set it up is shown
the QR code at their next sign-in (or after their invitation link), and goes on once it's on. A
[passkey](#passkeys) counts as both steps. Someone already signed in isn't signed out when it's turned on.

## Passkeys

A passkey signs you in with your device's fingerprint, face or PIN, instead of your password and a code: it's two steps in
one (the device and its lock), so no code is asked after it. Its private half stays on your device or in your password
manager; Gitberth keeps only its public key.

1. On **Your account**, under **Passkeys**, give it a **Name** (the device or password manager it's in) and click
   **Add a passkey**. Your browser asks you to confirm with your fingerprint, face or PIN.
2. To sign in with it, click **Sign in with a passkey** on the sign-in page and pick it.

Each passkey is listed with when it was added and last used, and **Remove** takes one out (remove it from the device
too). Browsers offer passkeys only on **https**, or on **localhost**: when Gitberth is opened over plain http on the LAN,
the sign-in and account pages say so instead of offering them. A passkey belongs to the address it was made at (its
host name): one made at `https://gitberth.example.com` works there only.

## Sign in with Google or GitHub

Each person can link their Google or GitHub account and sign in with it after. Gitberth stays invite-only: a sign-in with
an account nobody linked is refused and makes no one, and an email address that matches links nothing. Accounts are known
by the provider's own ID for them, so a changed GitHub login or Google email still signs the same person in.

**Setting it up (an Owner):** in **Settings › Sign-in**, each provider shows the **Callback address to register**, for
the address you opened Gitberth at.

- **GitHub:** on GitHub, open your settings › Developer settings › OAuth Apps › **New OAuth App**, give it that callback
  address (any address works, plain http on the LAN too), then paste its **Client ID** and a new **Client secret** into
  Gitberth and click **Save**.
- **Google:** in the Google Cloud console, under APIs and services › Credentials, create an **OAuth client ID** for a web
  application with that callback address as an authorized redirect URI, then paste its client ID and secret and click
  **Save**. Google takes only https addresses (or localhost): its button shows only where Gitberth is opened over https.

The secret is kept encrypted and never shown again; paste a new one to replace it. **Remove** takes a provider's button
away; linked accounts stay linked for when it's saved again.

**Linking your account:** on **Your account**, under **Google and GitHub**, click **Link** next to the provider and agree
at its page. **Unlink** ends it. A link starts only from that button (the page asks Gitberth for a one-time ticket first,
which only your signed-in page can get), and it comes back only to the browser that started it, so a copy of your
sign-in's cookie (which an app on another port of Gitberth's host may get) can't link someone else's account to you. Then **Sign in with GitHub** (or Google) on the sign-in page signs you in; with
two-step sign-in on, the code is still asked after it.

Every sign-in way is in the [audit log](audit-log.md): two-step sign-in turned on, off, reset or required
(`auth.twostep.on`, `auth.twostep.off`, `auth.twostep.reset`, `auth.twostep.required`), a recovery code used and new
ones made (`auth.recovery.used`, `auth.recovery.new`), a passkey added or removed (`auth.passkey.added`,
`auth.passkey.removed`), an account linked or unlinked (`auth.account.linked`, `auth.account.unlinked`), a provider saved
or removed (`auth.provider.changed`, `auth.provider.removed`), and each sign-in with how it was made (with a password, a
code, a recovery code, a passkey, Google or GitHub). API tokens are unaffected by all of it: a token signs nothing in
and asks for no code.

## API tokens

Each [API token](ai-agents.md) belongs to the person who made it, and never does more than they may, however its access
level reads: a Developer's Admin token changes apps but no Gitberth settings and gives no app access to the host, and a
Viewer's tokens read only. A token
of someone whose role is made lower is bounded by the new role at once; a removed person's tokens go. Owners and Admins
see everyone's tokens in **Settings › AI agents and API**, each with whose it is, and can revoke any of them.

## Limits

- Gitberth sends no email: invitation and reset links are sent by whoever makes them, and two-step codes come only from
  an authenticator app (no text messages or emails).
- Passkeys work only where Gitberth is opened over https or on localhost, and only at the address they were made at.
  Google needs https (or localhost) for its callback too; GitHub doesn't.
- A GitHub OAuth app has one callback address: sign-ins with GitHub work from that address of Gitberth's only.
- Sign-ins in the middle of their second step are kept in memory: a restart of Gitberth then asks for the password again.
- The roles are the four above; there are no per-app permissions.
- An Admin can take over the host and Gitberth (through an app given access to the host), so Admin is for people you'd
  trust with the server.
- An app's scheduled commands and release command keep running when an Admin gives it access to the host: look at them
  first. Its repo's branch decides what it runs too, so give it access only if you trust everyone who can push there.
- A Viewer still reads every app's logs and settings, which an app may have written a secret into.

## Related

- [Security](../concepts/security.md#sign-in-and-the-lockout)
- [Guest passes](guest-passes.md)
- [AI agents and the API](ai-agents.md)
- [Gitberth's settings](../reference/gitberth-settings.md#users)
