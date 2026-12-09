---
title: Configuration
parent: Server
nav_order: 2
---

# Configuration
{: .no_toc }

1. TOC
{:toc}

The server reads, in this order (later wins):
1. `appsettings.json` next to the program;
2. `appsettings.Production.json` from the file named by `HOMEPAGE_CONFIG` (installs: `/opt/homepage/config/appsettings.Production.json`);
3. environment variables with the `HOMEPAGE_` prefix, `__` between levels (for example `HOMEPAGE_Updates__Channel=prerelease`).

Restart after a change: `sudo systemctl restart homepage`. Settings an administrator changes in the admin are kept in
the database instead (see [Settings in the database](#settings-in-the-database)).

## Example

```jsonc
{
  "ConnectionStrings": { "Default": "Host=127.0.0.1;Port=5432;Database=homepage;Username=homepage;Password=…;SSL Mode=Disable" },
  "Site":    { "Urls": "http://127.0.0.1:5080", "Certificate": "", "CertificateKey": "",
               "ForwardedHeaders": { "Enabled": true, "KnownProxies": [], "KnownNetworks": [] } },
  "Paths":   { "Data": "/opt/homepage/data", "Backups": "/opt/homepage/backups" },
  "Updates": { "GitHubRepository": "BarPos/Homepage", "Channel": "stable", "CheckIntervalHours": 24, "GitHubToken": "" }
}
```

## ConnectionStrings

| Key | Default | |
|---|---|---|
| `Default` | — | Npgsql connection string. **PostgreSQL 16+ is required.** The file holding it is readable only by root and `homepage`. |

## Site

| Key | Default | |
|---|---|---|
| `Urls` | `http://127.0.0.1:5080` | Kestrel URLs, `;`-separated. `https://0.0.0.0:443` serves HTTPS itself (needs `Certificate`). IPv6: `http://[::]:5080`. |
| `Certificate` | — | PEM certificate (chain) for HTTPS. Not used for `http://` URLs. |
| `CertificateKey` | — | PEM private key |
| `ForwardedHeaders:Enabled` | `false` | Trust `X-Forwarded-For`, `-Proto` and `-Host` from a reverse proxy, so sign-in limits and the audit log see the visitor's address, and cookies are marked secure behind HTTPS. **Turn it on behind Caddy or nginx.** |
| `ForwardedHeaders:KnownProxies` | `[]` | IP addresses whose forwarded headers are trusted. Loopback is always trusted, so a proxy on the same machine needs nothing here. |
| `ForwardedHeaders:KnownNetworks` | `[]` | Networks whose forwarded headers are trusted (CIDR, e.g. `10.0.0.0/24`) |
| `Cloudflare` | `true` | Behind Cloudflare's proxy: take the visitor's address from `CF-Connecting-IP`, but only on requests that come from [Cloudflare's networks](https://www.cloudflare.com/ips/) (directly, or through a trusted proxy on this server). Without it, sign-in limits and the audit log see Cloudflare's addresses, and a block would hit every visitor of that Cloudflare data center. |
| `CloudflareTunnel` | `false` | A [Cloudflare Tunnel](https://developers.cloudflare.com/cloudflare-one/connections/connect-networks/) (`cloudflared` on this machine) is the only way in: `CF-Connecting-IP` is also taken from requests from this machine. **Only** when nothing else on this machine passes requests from the internet to Homepage: a proxy that the internet can reach directly would pass on a made-up header. |
| `CloudflareNetworks` | `[]` | More networks to treat as Cloudflare, should Cloudflare add some (CIDR) |

Behind Cloudflare, the visitor's address (in the audit log, for sign-in limits and blocks, rate limits, analytics
countries) comes from Cloudflare's `CF-Connecting-IP`:

| Setup | Settings |
|---|---|
| Cloudflare → Homepage (HTTPS on port 443) | nothing to do (`Cloudflare` is on) |
| Cloudflare → Caddy or nginx on this server → Homepage | `ForwardedHeaders:Enabled` (the installer sets it for the plain-HTTP setup), so the proxy's report of Cloudflare's address is used, and then Cloudflare's report of the visitor's |
| Cloudflare Tunnel (`cloudflared`) → Homepage | `CloudflareTunnel: true` |

A request that does not come from Cloudflare keeps its own address, whatever `CF-Connecting-IP` it sends. To check,
fail a sign-in on purpose and look at the address in the **Audit log**: it should be yours, not one of
[Cloudflare's](https://www.cloudflare.com/ips/). Cloudflare's *Email
Address Obfuscation* may stay on: the admin and the parts of pages loaded later (search, *Load more*) are sent with
`Cache-Control: no-transform`, which tells Cloudflare not to rewrite them, so addresses there are not replaced with
`[email protected]` links.

The admin cookie is `Secure` when the request is HTTPS (directly, or as reported by a trusted proxy). Over plain HTTP
without a proxy, sign-in works but the password and cookie travel unencrypted: use that only on a trusted network.

## Paths

| Key | Default | |
|---|---|---|
| `Data` | `/opt/homepage/data` | Media uploads (`media/`), Data Protection keys (`keys/`), staged updates (`updates/`), the country database (`geo/`). The only folder the service may write. |
| `Backups` | `/opt/homepage/backups` | Database dumps taken by `update.sh` and archives from `backup.sh` (root only) |

Relative paths are resolved against the program folder.

## Updates

| Key | Default | |
|---|---|---|
| `GitHubRepository` | `BarPos/Homepage` | `owner/name` of the release repository. **Blank = updates off** (the country database download is separate: turn off *Look up countries* in Analytics for no network calls at all). |
| `Channel` | `stable` | `stable` = latest release; `prerelease` = newest release including prereleases |
| `CheckIntervalHours` | `24` | Release check interval |
| `GitHubToken` | — | Only for a private repository |

## Analytics

| Key | Default | |
|---|---|---|
| `GeoDatabase` | — | A country database in MaxMind DB format (`GeoLite2-Country.mmdb`, `dbip-country-lite.mmdb`, …) that you keep up to date. Empty: Homepage downloads the free DB-IP country database to `data/geo/` monthly while country lookup is on. |

The other analytics settings (on or off, country lookup, how long to keep visits, time zone) are in the admin
(see [Analytics](../admin/analytics.md)).

## Mail

The SMTP server for every email the site sends ([forms](../admin/forms.md), [mailing lists](../admin/mail.md), account
notices). Without `Host` and `FromAddress`, emails wait in the outbox.

| Key | Default | |
|---|---|---|
| `Host` | — | SMTP server, e.g. `smtp.example.com` |
| `Port` | `587` | `587` (STARTTLS), `465` (TLS from the start) or `25` |
| `Security` | `Auto` | `Auto` (TLS on 465, STARTTLS when offered otherwise), `StartTls`, `SslOnConnect`, `None` |
| `Username`, `Password` | — | Sign-in, when the server needs one. Never shown in the admin. |
| `FromAddress` | — | The sender, e.g. `site@example.com`. Use an address your SMTP server may send for (SPF, DKIM). |
| `FromName` | — | Shown as the sender's name, e.g. `My website` |
| `MaxPerMinute` | `60` | Sending speed; lower it for providers with hourly limits |

In `/opt/homepage/config/appsettings.Production.json` (readable only by root and `homepage`):

```jsonc
"Mail": { "Host": "smtp.example.com", "Port": 587, "Username": "site@example.com", "Password": "…",
          "FromAddress": "site@example.com", "FromName": "My website" }
```

or as environment variables: `HOMEPAGE_Mail__Host=smtp.example.com`, `HOMEPAGE_Mail__Password=…`, and so on.

Links in emails (confirm, unsubscribe, the admin) use the site address from **Settings**, or the address of the
request that caused the email.

## Turnstile

[Cloudflare Turnstile](https://developers.cloudflare.com/turnstile/) checks that a person, not a script, sends a
form. It is free and works whether or not the site is behind Cloudflare's proxy. Create a widget in the Cloudflare
dashboard (*Turnstile → Add widget*, the site's domain, mode *Managed*), then set its keys. With both keys set, the
check is on in these places; each can be turned off:

| Key | Default | |
|---|---|---|
| `SiteKey` | — | The widget's site key (public, shown in pages) |
| `SecretKey` | — | The widget's secret key (only the server uses it, to confirm answers with Cloudflare) |
| `Forms` | `true` | Forms made under [Forms](../admin/forms.md) |
| `Subscribe` | `true` | The Newsletter sign-up block |
| `SignIn` | `true` | The admin sign-in page |
| `Appearance` | `interaction-only` | `interaction-only`: visitors see nothing unless Cloudflare suspects a bot and asks for a click ("Verify you are human"). `always`: the box is always shown. |

```jsonc
"Turnstile": { "SiteKey": "0x4AAAAAAA…", "SecretKey": "0x4AAAAAAA…" }
```

The check starts only when someone starts using a form (clicks into a field, or presses Send before that), not on
every page view: Cloudflare counts every answer it hands out, and answers for forms nobody sends would show up in its
dashboard as answers the site never confirmed. Pressing Send before the check has finished simply waits for it.

The server confirms every answer with Cloudflare (`challenges.cloudflare.com`), once, for its own place (a check
made for a form does not work at sign-in). If Cloudflare cannot be reached, forms and sign-ups are refused for the
moment ("try again in a minute"), but sign-in goes ahead (its own limits still apply) so an outage cannot lock
administrators out; the audit log notes it. A failed check at sign-in counts as a failed sign-in, so scripts are
blocked like password guessers. To try it locally, Cloudflare's test keys always pass: site key
`1x00000000000000000000AA`, secret key `1x0000000000000000000000000000000AA`.

## Logging

Standard ASP.NET Core logging (`Logging:LogLevel`). The service logs to the journal: `journalctl -u homepage -f`.

## Settings in the database

These are changed in the admin and kept in the `settings` table, so they survive updates and are part of every backup.

| Where | Setting | |
|---|---|---|
| **Settings** | Site title, tagline | Shown in the header and in page titles |
| | Public address | `https://www.example.com`: used in RSS, the sitemap and canonical links. Empty = the address of the request. |
| | Home page | What `/` shows: a published page, or a blog's list of posts |
| | Logo, favicon | Images from Media. The logo is shown by the *Logo / site name* block and falls back to the title. |
| | Default group for new content | Preselected when someone creates a page or post |
| **Themes** | Active theme, design tokens, custom CSS, header and footer | See [Themes](../admin/themes.md) |
| **Menus** | Menus and their links | See [Media and menus](../admin/media-menus.md) |
| **Blogs** | Blogs, their addresses, descriptions and page sizes | See [Blogs](../admin/blogs.md) |
| **Users & permissions** | Accounts, groups, roles and grants | See [Permissions](../permissions.md) |
