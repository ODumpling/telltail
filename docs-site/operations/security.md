# Security

## Sign-in and first-run setup

The UI and API need a signed-in user. On a new server, the first visit creates the first **Admin** account. Anyone who reaches a new server first can do this, so create the admin before exposing the server to others. Setup is refused as soon as any user exists.

- Passwords need at least 12 characters.
- Five wrong passwords lock the account for 5 minutes, and a locked-out user is refused by the password form and single sign-on (OIDC, SAML) until then. [Windows sign-in](#windows-integrated-sign-in) ignores the lockout: a Kerberos ticket isn't a password guess, and anyone can type wrong passwords for a user, so honouring it would let them refuse that user's Windows sign-in again and again. Only a user with a password can be locked out: a TellTail one, or for a linked [LDAP](#directory-sign-in-ldap) user the directory's. Wrong passwords for a user without one (an OIDC, SAML, Windows or directory user whose password the directory doesn't check) count for nothing, so nobody can lock them out of their own sign-in, and are answered as any wrong password. An unknown user name, a user without a password, and a disabled or locked-out user (refused before their password is checked) have the password checked against a stand-in hash, so the answer takes about as long as a wrong password's. With [LDAP](#directory-sign-in-ldap) password sign-in on, a user name that isn't a local user's is answered after a directory search instead, which takes as long as the directory does.
- <span id="sign-in-rate-limits"></span>Setup and sign-in are also rate limited (`Auth:LoginAttemptsPerMinute`, default 10, a minute per client address; [SAML](#single-sign-on-saml) and [Windows](#windows-integrated-sign-in) sign-in have limits of their own). Every sign-in limit has two tiers, and a request must pass both: per client address, and, for an IPv6 client, ten times that per /64, shared by all of its addresses (a host usually has a whole /64, so it can't take a fresh address, and allowance, per attempt). On an intranet where SLAAC puts many hosts in one /64, each host still has its own allowance, but together they share the /64's: raise `Auth:LoginAttemptsPerMinute` (every limit and tier scales with it) if they sign in in bursts. One host of such a /64 that cycles through addresses can use up the /64's allowance for every host in it, and clients behind Teredo, 6to4 or NAT64 gateways can share one /64 too. Behind a reverse proxy, see [HTTPS](#https): without forwarded headers every client has the proxy's address.
- Sessions use the `TellTail.Auth` cookie (HttpOnly, SameSite=Strict), valid for 7 days and renewed while in use.
- Every request reloads the user: role changes apply immediately, and disabling, deleting or resetting a user's password ends their sessions and revokes their [access tokens](#access-tokens).
- `Auth:Enabled=false` turns sign-in off entirely: every API is open and the UI skips setup and sign-in, and there are no access tokens (none are needed). Only for local development; ingest API keys are unaffected.

## Roles

Each user has exactly one role. Admins manage users under **Settings › Users**.

| | Viewer | Editor | Admin |
| --- | :---: | :---: | :---: |
| Search events and traces, run queries, live tail; use the [assistant](/features/assistant) once an Admin turns it on | ✓ | ✓ | ✓ |
| View signals, dashboards, alert rules and channel names, pinned events; storage usage | ✓ | ✓ | ✓ |
| Create, edit and delete signals, dashboards, alert rules and channels; pin and unpin events |  | ✓ | ✓ |
| Users, API keys, redaction, parsing pipelines, ingest filters, event forwarding, retention, storage migration, assistant settings, audit log |  |  | ✓ |

The UI hides what a role can't do, and the server enforces it. Admins can't change their own role or disable or delete themselves, and at least one enabled Admin always remains.

To limit which events, spans and attributes some Viewers, Editors or read keys can read (one tenant's, say, without emails), give them an [access policy](/operations/access-policies).

## API access

- **Ingest** uses [API keys](/ingest/#api-keys), never the sign-in cookie. [Syslog](/ingest/syslog) and [GELF](/ingest/gelf) listeners (UDP, TCP and TLS) are the exception: they can't carry a key, so anyone who reaches their ports can send events (GELF over HTTP, `POST /ingest/gelf`, takes a key like other ingest). They are off by default; when on, bind them to an internal address and firewall them. TCP and TLS listeners cap open connections (`MaxConnections`) and close any that go quiet for `IdleTimeout`; while more than half the slots are taken, they also close any that have sent no complete message within `FirstMessageTimeout` (30 seconds; TLS: after the handshake), so silent connections can't hold every slot. GELF UDP listeners drop messages larger than `MaxMessageSize` once decompressed (128 KiB by default); that guard is per message, so a flood of small compressed datagrams is bounded by the listeners' memory budget (`MaxBufferedBytes`) and, once queued, by the ingest queue's count of events (`Ingest:QueueCapacity`), not their size.
- **Reading** (`GET /api/events`, `/api/events/{id}`, `/api/query`, `/api/traces`, `/api/traces/{id}`, `/api/traces/services` (and its per-service reads), `/api/traces/service-map`, `/api/properties`, live tail) accepts a signed-in user or an API key with the **Read events** permission. Use a read key for scripts that only read. A [public (browser) key](/ingest/browser) never reads, whatever the settings.
- Everything else needs a signed-in user with the right role: the sign-in cookie, or for scripts and the [command-line client](/guide/cli) a personal access token.
- **Outbound requests:** [event forwarding](/operations/forwarding) posts events from the server to the URLs Admins save, private and loopback addresses included (the `Alerts:Webhook:*` and `HttpChecks:*` address rules apply only to alert webhooks and HTTP checks), so only Admins can set outputs up. Redirects aren't followed and the output's API key is never returned or logged. [HTTP checks](/features/http-checks), which Editors set up, make requests from the server with the headers the Editor chooses (such as `Authorization`). By default they can reach private networks but not loopback, link-local or cloud metadata addresses (`HttpChecks:*`, checked on every connection), and use only `GET`, `HEAD` and `OPTIONS`; an Admin who adds `POST`, `PUT` or `PATCH` to `HttpChecks:AllowedMethods` lets Editors send a body they write to any address the policy allows, private networks included. Header values are never returned or logged, and the events never hold response bodies (see [what Editors can do](/features/http-checks#what-editors-can-do)). The [assistant](/features/assistant) sends requests to the model endpoint an Admin sets, under `Assistant:*` address rules like the webhooks'; its API key is write-only, and stored event or span data is sent only when the Admin turns on data sharing (redacted first).

### CSRF header

Requests that use the sign-in cookie and change something (anything but `GET`/`HEAD`), and every `POST` to `/api/auth/*` without an access token, must send the header `X-TellTail-Csrf` (any value). Browsers can't add it to cross-site requests without a CORS preflight, which the server never grants for it: it answers preflights only on the ingest endpoints, for [public keys'](/ingest/browser) origins, allowing only the ingest headers and never credentials. Requests without it get `400`. Ingest is exempt, and so are requests with an access token and no cookie: a cross-site page can't add the `Authorization` header either. The SAML assertion consumer (`POST /api/auth/saml/acs`) is exempt too, since the identity provider's page posts to it cross-site; it signs no one in by itself (see [SAML](#single-sign-on-saml)). A request with both the cookie and a token still needs the header (and acts as the token's user).

```sh
curl -c jar -b jar -H 'X-TellTail-Csrf: 1' -H 'Content-Type: application/json' \
  -d '{"userName":"admin","password":"..."}' http://localhost:5341/api/auth/login
```

### Access tokens

A personal access token lets a script or the [command-line client](/guide/cli) act as you, with your role: everything you can do in the UI, including managing signals, dashboards, alerts and (as an Admin) API keys and users, except what would turn it into a sign-in (see below). Create one under **Settings › Access tokens** (any role) and send it as `Authorization: Bearer ttu_…`.

```sh
curl -H "Authorization: Bearer $TELLTAIL_TOKEN" http://localhost:5341/api/signals
```

- The token is shown once; the server keeps only its SHA-256 hash. Tokens start with `ttu_` (API keys with `tt_`).
- Tokens always expire: 90 days by default, at most 365.
- Each request reloads the user and their role, so a role change applies at once. Disabling the user, resetting their password or deleting them revokes all their tokens (re-enabling doesn't bring them back). Revoke a single token under **Settings › Access tokens**; Admins see and revoke anyone's under **Settings › Users › Tokens**.
- A token can't create tokens, create users, set anyone's password (its own user's included), enable a disabled user or raise a user's role (Viewer → Editor → Admin): those need a password or single sign-on sign-in, and the server answers a token with `403`. So a leaked token can't be turned into a longer-lived token, a password or a sign-in cookie, nor give an account whose password the holder may know (a disabled one, or one with a lower role) its sign-in back or more access, and it never gets a cookie back. It can still demote and disable users (to contain an incident). It can create API keys (as an Admin), which can only send or read events. It can revoke itself (`telltail logout`); `POST /api/auth/logout` with a token signs nothing out.
- Single sign-on and LDAP users' tokens are checked against TellTail, not the identity provider or directory: removing someone there doesn't end their tokens before they expire. Disable (or delete) the user in TellTail too, which revokes them.
- The audit log records actions taken with a token under the token's user, with the token's name and id in the details (`Via access token 'cli on build-01' (#12)`).
- A token isn't an ingest key; ingest endpoints refuse it. Use an [API key](/ingest/#api-keys) to send events.
- On the live tail hub (`/hubs/tail`) only, a token may also come as the `access_token` query parameter, since browsers can't put headers on WebSockets. Elsewhere a token in the URL is ignored.
- When the token was last used is shown to within 5 minutes.

## HTTPS

Over plain HTTP, passwords and the sign-in cookie cross the network unencrypted, and the sign-in page says so. Use HTTPS for anything beyond `localhost`, either:

- **A TLS-terminating reverse proxy** (or Kubernetes ingress): set `ASPNETCORE_FORWARDEDHEADERS_ENABLED=true` so TellTail takes the scheme and client IP from `X-Forwarded-Proto` / `X-Forwarded-For`; the sign-in cookie is then `Secure`. Without it, every client has the proxy's address, so the whole organisation shares one client's [sign-in allowance](#sign-in-rate-limits). Only do this when clients can't reach TellTail except through the proxy, because it trusts those headers from anyone.
- **TellTail itself**: `ASPNETCORE_HTTPS_PORTS=5342`, `Kestrel__Certificates__Default__Path=/etc/telltail/tls.pfx` and `Kestrel__Certificates__Default__Password=...` (or `__Path` = a PEM certificate and `__KeyPath` = its PEM key). Keep or drop the HTTP port with `ASPNETCORE_HTTP_PORTS`.

To enforce it, set `Auth:RequireHttps=true`:

- Plain-HTTP requests to the UI and API are redirected to HTTPS with `307`, which keeps the method and body. The HTTPS port is `HTTPS_PORT` when set, else the one `https` port TellTail listens on (from `ASPNETCORE_HTTPS_PORTS`, the URLs or `Kestrel:Endpoints`; an `https` OTLP/gRPC listener doesn't count). When none is known, or there are several, plain HTTP is refused with `403`: set `HTTPS_PORT`.
- HTTPS responses send `Strict-Transport-Security` (one year; not for `localhost`), so browsers stop trying plain HTTP.
- The sign-in cookies (local and single sign-on) are always `Secure`: browsers never send them over plain HTTP.
- Ingest (`/ingest/*` and OTLP over HTTP and gRPC, which use API keys, not cookies) and `/health/*` probes stay on plain HTTP.

Behind a TLS-terminating proxy, TellTail sees HTTPS only with `ASPNETCORE_FORWARDEDHEADERS_ENABLED=true`; without it every request looks like plain HTTP.

## Cookie keys

The keys that protect sign-in cookies live in `keys/` in the data folder (in PostgreSQL in [scaled mode](/operations/scaling)). Without a configured certificate, a single Windows server encrypts them with DPAPI; elsewhere (and in scaled mode) they aren't encrypted at rest and a startup warning says so. Outside Windows the `keys/` folder is readable only by the service user. To encrypt new keys (on any platform, instead of DPAPI), point `DataProtection:CertificatePath` at a PFX file with a private key (`DataProtection:CertificatePassword` for its password; the same file on every node):

```sh
openssl req -x509 -newkey rsa:2048 -nodes -days 3650 -subj /CN=telltail-keys -keyout k.pem -out c.pem
openssl pkcs12 -export -inkey k.pem -in c.pem -out keys.pfx
```

Keep the certificate: keys it encrypted can't be read without it, and users would have to sign in again. Existing keys stay readable after you add it.

## Single sign-on (OIDC)

Optional, alongside passwords. Register TellTail with your identity provider as a confidential web client using the authorization code flow, with the redirect URI `https://<your-host>/api/auth/oidc/callback`, then set:

| Setting | Meaning |
| --- | --- |
| `Auth:Oidc:Authority` | Issuer URL, for example `https://login.example.com/realms/acme`. Setting it turns OIDC on |
| `Auth:Oidc:ClientId`, `Auth:Oidc:ClientSecret` | Client credentials (a public client can omit the secret and rely on PKCE) |
| `Auth:Oidc:DisplayName` | Sign-in button text: "Sign in with …" |
| `Auth:Oidc:AutoProvision` | `true` creates unknown users on their first sign-in; default `false` (only existing or linked users) |
| `Auth:Oidc:DefaultRole` | Role for new users, and for mapped users whose claim matches nothing: `Viewer` (default), `Editor` or `Admin` |
| `Auth:Oidc:RoleClaim` | ID token claim holding groups or roles (default `groups`) |
| `Auth:Oidc:Roles:Admin:0` (`Editor`, `Viewer`; `:1`, ...) | Claim values granting that role. When any are set, the provider owns the roles of users who sign in with it: each sign-in applies the highest match, else `DefaultRole` (the last enabled Admin is never demoted) |
| `Auth:Oidc:Scope` | Default `openid profile email` |

As environment variables, replace `:` with `__` (`Auth__Oidc__Authority`). Keep the client secret out of files you share.

- Sign-in uses the authorization code flow with PKCE. Each provider identity (issuer + subject) is linked to one TellTail user.
- A first sign-in whose **verified** email equals a local user's email or user name signs in as that user, so you can create `alice@example.com` under Settings › Users to pre-assign a role.
- **Groups:** each sign-in records every value of `RoleClaim`, mapped to a role or not, as the user's groups, which [access policies](/operations/access-policies#groups) can list (matched exactly).
- OIDC is refused until setup has created the first Admin.
- Behind a TLS proxy, set `ASPNETCORE_FORWARDEDHEADERS_ENABLED=true` (see [HTTPS](#https)) so the redirect URI uses `https`.

## Directory sign-in (LDAP)

Optional, alongside passwords and OIDC: users of a directory server (Active Directory, OpenLDAP, 389 Directory Server, FreeIPA, ...) sign in on the same form with their directory user name and password. TellTail binds as a service account, searches for the user, then binds as the user's entry with the password they typed (bind and search).

| Setting | Meaning |
| --- | --- |
| `Auth:Ldap:Url` | `ldaps://dc1.example.com` (port 636) or `ldap://...` (389) with `StartTls=true`. Setting it turns LDAP on |
| `Auth:Ldap:BindDn`, `Auth:Ldap:BindPassword` (or `BindPasswordFile`) | Service account that searches for users. Unset: search anonymously |
| `Auth:Ldap:SearchBase` | Where users are, for example `ou=people,dc=example,dc=com` |
| `Auth:Ldap:UserFilter`, `Auth:Ldap:UserNameAttribute` | How a user name finds its entry, and the attribute that names a new user (default `(uid={0})` and `uid`) |
| `Auth:Ldap:AutoProvision` | `true` creates unknown users on their first sign-in; default `false` (only users already linked) |
| `Auth:Ldap:DefaultRole` | Role for new users, and for mapped users whose groups match nothing: `Viewer` (default), `Editor`, `Admin` or `none` (refused) |
| `Auth:Ldap:Roles:Admin:0` (`Editor`, `Viewer`; `:1`, ...) | Groups granting that role, as DNs (`cn=telltail-admins,ou=groups,dc=example,dc=com`, recommended) or group names (`telltail-admins`, the value of the group's first RDN). When any are set, the directory owns the roles of users who sign in with it: each sign-in applies the highest match, else `DefaultRole` (the last enabled Admin is never demoted) |
| `Auth:Ldap:PasswordSignIn` | `false` turns directory passwords off on the login form, keeping the directory for [Windows sign-in](#windows-integrated-sign-in)'s `LdapGroups` alone (default `true`) |

All settings, with their defaults, are in the [configuration reference](/reference/configuration#auth). Typical values:

```sh
# Active Directory
Auth__Ldap__Url=ldaps://corp.example.com
Auth__Ldap__BindDn=CN=svc-telltail,OU=Service Accounts,DC=corp,DC=example,DC=com
Auth__Ldap__BindPasswordFile=/run/secrets/ldap-bind-password
Auth__Ldap__SearchBase=DC=corp,DC=example,DC=com
Auth__Ldap__UserFilter='(&(objectCategory=person)(objectClass=user)(sAMAccountName={0}))'
Auth__Ldap__UserNameAttribute=sAMAccountName
Auth__Ldap__Roles__Admin__0='CN=TellTail Admins,OU=Groups,DC=corp,DC=example,DC=com'

# OpenLDAP with groupOfNames groups (no memberOf overlay)
Auth__Ldap__Url=ldap://ldap.example.com
Auth__Ldap__StartTls=true
Auth__Ldap__BindDn=cn=telltail,ou=services,dc=example,dc=com
Auth__Ldap__BindPassword=...
Auth__Ldap__SearchBase=ou=people,dc=example,dc=com
Auth__Ldap__GroupSearchBase=ou=groups,dc=example,dc=com
Auth__Ldap__Roles__Editor__0=telltail-editors
```

- **Encryption:** `ldaps://` or StartTLS, with the server certificate checked against the operating system's trusted CAs and the host name. TellTail has no setting to skip the check: for a private CA, add it to the system trust store (Linux: or point `LDAPTLS_CACERT` at it, which the OpenLDAP client reads; in the container image, mount it and set that variable). On Linux and macOS the OpenLDAP client also reads its own configuration, which can weaken the check: the `LDAPTLS_REQCERT` environment variable and `TLS_REQCERT` in `ldap.conf`, `~/.ldaprc` or `./ldaprc` (`never` or `allow` accept any certificate). Keep them unset, or `demand`, on the server. Plain `ldap://` would send every password in clear text, so startup refuses it unless `Auth:Ldap:AllowUnencrypted=true` (testing only).
- **Groups:** by default from the user entry's `memberOf` attribute (Active Directory, and OpenLDAP with the memberOf overlay). Active Directory's `memberOf` lists neither the user's primary group (usually Domain Users) nor nested groups, and a user in more than 1500 groups gets only part of the list (TellTail doesn't read the rest), so map those through a group search. Otherwise set `Auth:Ldap:GroupSearchBase`: groups are searched for under it with `Auth:Ldap:GroupFilter` (default `(member={0})`, `{0}` = the user's DN; `(uniqueMember={0})` for `groupOfUniqueNames`, `(memberUid={1})` for `posixGroup`, `{1}` = the user name). Active Directory's nested groups: `(member:1.2.840.113556.1.4.1941:={0})` with a group search. Each sign-in records the DNs of the groups found, mapped to a role or not, as the user's groups, which [access policies](/operations/access-policies#groups) can list (as DNs or group names, matched as role mapping matches them).
- **Map roles by DN, at least Admin:** a group name such as `TellTail Admins` matches a group of that name anywhere the user's groups come from (any OU with `memberOf`; under `GroupSearchBase` with a group search), so anyone who can create a group there and join it would get the role. Startup logs a warning for each role mapped by name. DNs are compared ignoring case, spaces around `,` and `=`, and how a character is escaped (`\,` or `\2C`).
- **Which accounts the directory checks:** a user name that is a local user's (not linked to the directory) keeps signing in with its TellTail password, and the directory isn't asked. Any other user name is checked with the directory.
- **Name clashes and `LinkLocalUsers`:** a directory account whose user name a local user already has is refused, unless `Auth:Ldap:LinkLocalUsers=true`: then the local user is linked to it on its first sign-in and their TellTail password is removed. Two rules keep that from taking over an account:
  - The directory's user name (`UserNameAttribute`) must be the entry's only value of that attribute and equal the local user name exactly, ignoring case (ASCII letters only: no spaces trimmed, no other letters folded). Characters TellTail doesn't allow in user names are dropped only to name *new* users, never to find one to link: Active Directory's computer account `ADMIN$` (which any domain user may be able to create) doesn't link to `admin`.
  - A local Admin is never linked; they keep their TellTail password, and their password is never sent to the directory.

  Until a local user is linked, each of their sign-ins sends the password they type, which is their TellTail password, to the directory first (and a password the directory turns down is then checked as their TellTail password). Wrong passwords there can lock their directory account, and an admin of the directory could see them. Turn it on only when every local user name is the same person's in the directory, and only for the time it takes to move them.
- **Linking:** each directory account is linked to one TellTail user by its `objectGUID` (Active Directory) or `entryUUID` (OpenLDAP), else its DN; a deleted and recreated directory account is a new one.
- **Linked users** sign in only through the directory while LDAP is on: an Admin can't set their TellTail password. Users created by LDAP have none; turn LDAP off and set one to make them local users.
- **Injection and anonymous binds:** the user name is escaped in the filter (RFC 4515), so `*` or `)` can't widen the search, and a user name matching several entries is refused. An empty password, or one holding a NUL character (which the client library would cut short to an empty one), is refused before reaching the directory, since directories accept a DN with an empty password as an anonymous bind. For the same reason an empty service account password (an emptied `BindPasswordFile`) makes sign-in unavailable (`503`, logged) rather than searching anonymously.
- **Lockout:** sign-ins share the login rate limit (`Auth:LoginAttemptsPerMinute`), and a linked user's wrong passwords count toward the same lockout as a local password (5 failures: 5 minutes), whichever of the account's names (`uid`, `mail`, ... as `UserFilter` allows) is typed. Only the directory's invalid credentials answer (result code 49) is a wrong password. When it turns the bind down for another reason (busy, unavailable, unwilling to perform, strong authentication required, ...: logged), the answer is the same `401`, but nothing is counted, so a directory incident doesn't lock users out. A locked-out or disabled user's password is never sent to the directory, whichever name is typed: the TellTail user is looked up from the entry the search finds, before the bind. If that lookup fails, sign-in answers `503` (logged) without binding. Once locked out, the answer is the same whether the password is right or wrong. The wrong passwords before that are real binds, though: they reach the directory and count toward its own lockout policy, so anyone who can reach the form can send a user's directory account five failed binds every 5 minutes. Turn `Auth:Ldap:PasswordSignIn` off when the password form isn't needed (for example, when users sign in with [Windows](#windows-integrated-sign-in) and the directory only supplies groups). A directory that answers wrong passwords with a code other than 49 is limited only by the login rate limit, not by the lockout.
- **Disabling:** disable the user in TellTail to end their sessions and tokens at once; removing them in the directory stops new sign-ins only. Deleting the user isn't enough with `AutoProvision=true`: their directory account would create them again at its next sign-in. With `Roles` set, removing them from every mapped group (with `DefaultRole=none`) refuses their next sign-in.
- **Slow or unreachable directory:** sign-in answers `503` and the reason is logged. `Auth:Ldap:Timeout` bounds connecting and each search, and on Linux each bind and StartTLS too: at startup TellTail sets the OpenLDAP client's own timeouts to it (if it can't, it logs a warning; set the `LDAPNETWORK_TIMEOUT` and `LDAPTIMEOUT` environment variables, in seconds, instead). On macOS, which uses the same client, TellTail doesn't set them: startup warns, and the environment variables do it instead. The whole sign-in (connect, binds, searches) is given up after three times that, since on Windows a bind isn't bounded by it; a directory call still running after twice that is logged as an error. At most `Auth:Ldap:MaxConcurrentSignIns` sign-ins (default 16) wait for the directory at once, each holding a thread; while they do, further sign-ins answer `503` at once.
- **Name probing:** while the directory is down, a local user's name still gets `401` for a wrong password and other names get `503`, which tells which names are local users.
- LDAP is refused until setup has created the first Admin.
- **Client library:** on Linux and macOS the server uses OpenLDAP's `libldap`: it is in the container image; for the Linux service install it (`libldap2` on Ubuntu 24.04 and Debian 13, `libldap-2.5-0` on Debian 12, `openldap` on RHEL). Startup fails with that hint when LDAP is configured and the library is missing. Windows has its own.

## Single sign-on (SAML)

Optional, alongside passwords, OIDC and LDAP: users sign in with a SAML 2.0 identity provider (Microsoft Entra ID, Okta, Keycloak, AD FS, ...) through a "Sign in with …" button on the login page. Sign-in starts at TellTail (SP-initiated); register TellTail with the identity provider as a SAML application with:

| At the identity provider | Value |
| --- | --- |
| Entity ID (identifier, audience) | `https://<your-host>/api/auth/saml/metadata`, or `Auth:Saml:EntityId` |
| Assertion consumer service (reply URL), HTTP-POST | `https://<your-host>/api/auth/saml/acs` |
| Metadata to import | `https://<your-host>/api/auth/saml/metadata` |
| NameID | A persistent, never reassigned identifier of the user (not an email address that can change hands) |
| Attributes | The user's email (`email`) and groups or roles (`groups`), or set `EmailAttribute` and `RoleAttribute` to the names it sends |

Then set:

| Setting | Meaning |
| --- | --- |
| `Auth:Saml:IdpMetadataUrl` | The identity provider's metadata URL (HTTPS). Setting it turns SAML on; TellTail reads the entity ID, sign-on URL and signing certificates from it |
| `Auth:Saml:IdpEntityId`, `Auth:Saml:IdpSsoUrl`, `Auth:Saml:IdpCertificate` (or `IdpCertificateFile`) | Instead of metadata: the identity provider's entity ID, sign-on URL (HTTP-Redirect) and signing certificate(s). Setting `IdpSsoUrl` turns SAML on |
| `Auth:Saml:BaseUrl` | TellTail's public URL as browsers reach it, `https://<your-host>` (required) |
| `Auth:Saml:DisplayName` | Sign-in button text: "Sign in with …" |
| `Auth:Saml:AutoProvision` | `true` creates unknown users on their first sign-in; default `false` (only users already linked) |
| `Auth:Saml:DefaultRole` | Role for new users, and for mapped users whose attribute matches nothing: `Viewer` (default), `Editor`, `Admin` or `none` (refused) |
| `Auth:Saml:RoleAttribute` | Attribute holding groups or roles (default `groups`) |
| `Auth:Saml:Roles:Admin:0` (`Editor`, `Viewer`; `:1`, ...) | Attribute values granting that role. When any are set, the identity provider owns the roles of users who sign in with it: each sign-in applies the highest match, else `DefaultRole` (the last enabled Admin is never demoted) |

All settings, with their defaults, are in the [configuration reference](/reference/configuration#auth). Typical values:

```sh
# Microsoft Entra ID (Enterprise applications › New application › Create your own, SAML)
Auth__Saml__IdpMetadataUrl=https://login.microsoftonline.com/<tenant-id>/federationmetadata/2007-06/federationmetadata.xml?appid=<app-id>
Auth__Saml__BaseUrl=https://telltail.example.com
Auth__Saml__EmailAttribute=http://schemas.xmlsoap.org/ws/2005/05/identity/claims/emailaddress
Auth__Saml__RoleAttribute=http://schemas.microsoft.com/ws/2008/06/identity/claims/groups
Auth__Saml__Roles__Admin__0=<object id of the admins group>

# Okta, Keycloak (a SAML client with "Sign documents" on and a "groups" mapper), AD FS
Auth__Saml__IdpMetadataUrl=https://idp.example.com/.../metadata
Auth__Saml__BaseUrl=https://telltail.example.com
Auth__Saml__Roles__Editor__0=telltail-editors
```

AD FS's metadata is at `https://<adfs-host>/FederationMetadata/2007-06/FederationMetadata.xml`. If the metadata URL serves an `EntitiesDescriptor` aggregate (several entities in one document), set `Auth:Saml:IdpEntityId` to the identity provider's entity ID: TellTail uses that entity's entry, and refuses an aggregate without it (sign-in fails, and the log says why). If the identity provider refuses the NameID format TellTail asks for (persistent; it answers with an `InvalidNameIDPolicy` status), set `Auth:Saml:NameIdFormat` to one it sends, or to an empty value to ask for none. Only NameIDs of the format asked for are accepted: one with no format, or the unspecified one, only with `Auth:Saml:AllowUnspecifiedNameIdFormat=true`. With `NameIdFormat` empty, any format is accepted, and the same NameID value in two formats is one user: the link is the entity ID and the NameID value, not its format.

- **Signatures:** every response must carry a valid signature, on the assertion or on the response holding it, from one of the identity provider's certificates (the configured ones, else the metadata's). Certificates are trusted as given (pinned), not by chain or revocation. Signature wrapping is guarded against: only the assertion the signature covers is read. SHA-1 signatures and digests are refused unless `Auth:Saml:AllowSha1=true` (startup warns while it is). Encrypted assertions are decrypted with `Auth:Saml:CertificateFile` (a PFX file with TellTail's certificate and private key, published in its metadata), which also signs sign-in requests with `Auth:Saml:SignAuthnRequests=true`. Only RSA-OAEP key transport and AES content encryption are decrypted: RSA PKCS#1 v1.5 (`rsa-1_5`) and other algorithms are refused. AES-CBC stays accepted, next to AES-GCM, as it is the default of most identity providers (Microsoft Entra ID, AD FS, Okta, Keycloak); every refused response gets the browser the same answer.
- **Checks:** the response and the assertion must come from the identity provider's entity ID, be addressed to TellTail's assertion consumer URL (`Destination`, required on a signed response, and the bearer confirmation's `Recipient`) and entity ID (`Audience`), answer a sign-in request TellTail made (`InResponseTo`), and be within their validity period (allowing `Auth:Saml:ClockSkew`, default 2 minutes). Responses larger than 512 KiB or holding a DTD are refused. Metadata is fetched over HTTPS only (at most 1 MiB, 10 seconds), on the first sign-in and every `IdpMetadataRefreshInterval` (default an hour); a failed fetch is retried after a minute, not sooner: until then the last good copy is kept, or, with none yet, sign-in fails at once without fetching again. The metadata client makes no retries of its own. A signature none of the metadata's certificates verifies fetches the metadata early, at most once a minute, so a rotated certificate is picked up without waiting for the refresh interval (configured certificates aren't: add the new one to `IdpCertificate` before the identity provider switches). A fetch runs to its end (or its 10 seconds) even when the browser whose request started it gives up, so it isn't cancelled for the requests waiting on it, and an early fetch isn't wasted.
- **Replays and login CSRF:** each assertion is accepted once, and each sign-in request answered once, on every node (recorded in the metadata database until they expire). Starting sign-in sets a state cookie (`SameSite=Lax`, 15 minutes; a browser keeps at most 5 unfinished sign-ins, whose cookies add at most about 4 KB to its requests, so a proxy's header limit isn't reached; starting another drops the oldest); the assertion consumer, which the identity provider's page posts to cross-site (so it is exempt from the [CSRF header](#csrf-header)), only validates the response and sends the browser on to `/api/auth/saml/complete`, which signs in only in the browser holding the state cookie of that request. So a response captured or obtained elsewhere can't sign someone else's browser in, and the sign-in cookie keeps `SameSite=Strict`.
- **Linking:** each identity (the identity provider's entity ID + the NameID) is linked to one TellTail user. Transient NameIDs, which change at every sign-in, are refused, and so is any NameID format other than `NameIdFormat` when it is set. An identity unknown to TellTail creates a user with `AutoProvision=true` (named after `UserNameAttribute`, else the email, else the NameID; a `-2`, `-3`, ... suffix when taken), else is refused.
- **Name clashes and `LinkLocalUsers`:** a new identity is never signed in as an existing local user, unless `Auth:Saml:LinkLocalUsers=true`: then a local user whose user name equals the identity's user name (`UserNameAttribute`'s only value, else the NameID) exactly, ignoring case (ASCII letters only), is linked to it on its first sign-in and their TellTail password is removed. Local Admins, and users already linked to single sign-on or LDAP, are never linked. Turn it on only while moving users whose names are the same person's at the identity provider.
- **Groups:** each sign-in records every value of `RoleAttribute`, mapped to a role or not, as the user's groups, which [access policies](/operations/access-policies#groups) can list (matched exactly). They wait in the metadata store, with the record that keeps the assertion from being used again, until the browser comes back to `/complete` (within two minutes), which clears them.
- **Disabling:** disable the user in TellTail to end their sessions and tokens at once; disabling them at the identity provider stops new sign-ins only. Deleting the user isn't enough with `AutoProvision=true`: their next sign-in creates them again.
- **Not supported:** IdP-initiated sign-in (an unsolicited response, such as a tile in the identity provider's app portal, is refused: link the tile to `https://<your-host>/api/auth/saml/login` instead) and single logout (signing out of TellTail doesn't sign out of the identity provider, and the reverse).
- SAML sign-in is refused until setup has created the first Admin. SAML sign-in has its own rate limit, apart from password sign-in's so neither can use up the other, with the same [two tiers](#sign-in-rate-limits): three times `Auth:LoginAttemptsPerMinute` per client address (30 a minute by default; ten times that per IPv6 /64), of which starting sign-in and the assertion consumer each take one (`/complete` takes none: it does nothing without the assertion consumer's ticket). Over it, the browser lands on the login page, which says to try again in a minute. The page to return to after sign-in is kept in the state cookie up to 512 bytes (as JSON-escaped); a longer one returns to Events. Refused sign-ins are recorded in the audit log with the reason (never the assertion) and land on the login page with an error.

## Windows integrated sign-in

Optional, alongside passwords, OIDC, LDAP and SAML: users on computers joined to an Active Directory domain sign in with the Windows account they are logged on with, with no password to type, through a "Sign in with Windows" button on the login page (or on their own, with `AutoSignIn`). The button opens `GET /api/auth/windows/login`, which answers `401` with `WWW-Authenticate: Negotiate`; the browser answers with a Kerberos ticket, and TellTail signs the user in with its usual cookie and returns them to the page they came from. Only that path takes Negotiate: other requests never ask for it, so browsers outside the domain see the normal login page.

| Setting | Meaning |
| --- | --- |
| `Auth:Windows:Enabled` | `true` turns Windows sign-in on |
| `Auth:Windows:DisplayName` | Sign-in button text: "Sign in with …" (default `Windows`) |
| `Auth:Windows:AutoProvision` | `true` creates unknown users on their first sign-in; default `false` (only users already linked) |
| `Auth:Windows:DefaultRole` | Role for new users, and for mapped users whose groups match nothing: `Viewer` (default), `Editor`, `Admin` or `none` (refused) |
| `Auth:Windows:Roles:Admin:0` (`Editor`, `Viewer`; `:1`, ...) | Groups granting that role (see [Groups](#windows-groups)). When any are set, Windows sign-in owns the roles of users who sign in with it: each sign-in applies the highest match, else `DefaultRole` (the last enabled Admin is never demoted) |
| `Auth:Windows:UserNameFormat` | How new users are named: `Account` (`alice`, default) or `Qualified` (`alice@CORP`, or `alice@CORP.EXAMPLE.COM` for a Kerberos principal) |
| `Auth:Windows:AutoSignIn` | `true`: the login page starts Windows sign-in by itself |
| `Auth:Windows:AllowNtlm` | `true` also accepts NTLM (see [NTLM](#windows-ntlm)) |
| `Auth:Windows:LdapGroups`, `Auth:Windows:LdapUserFilter` | Read groups from the `Auth:Ldap` directory instead of the Windows token: needed off Windows |
| `Auth:Windows:Realms:0` (`:1`, ...) | Kerberos realms (`CORP.EXAMPLE.COM`) and NetBIOS domains (`CORP`) whose accounts may sign in (see [Realms](#windows-realms)). Default: with `LdapGroups`, the realm of `Auth:Ldap:SearchBase`; on Windows, the server's domain (or, without `LdapGroups` on a server joined to none, its local accounts); otherwise required |

All settings, with their defaults, are in the [configuration reference](/reference/configuration#auth). Typical values:

```sh
# Server on Windows, in the domain
Auth__Windows__Enabled=true
Auth__Windows__AutoProvision=true
Auth__Windows__Roles__Admin__0='CORP\TellTail Admins'
Auth__Windows__Roles__Editor__0=S-1-5-21-1004336348-1177238915-682003330-1107

# Server on Linux (or in a container): a keytab, and groups from the directory
# (accounts of CORP.EXAMPLE.COM only: the realm of the search base)
KRB5_KTNAME=FILE:/etc/telltail/kerberos/telltail.keytab
Auth__Windows__Enabled=true
Auth__Windows__AutoProvision=true
Auth__Windows__LdapGroups=true
Auth__Windows__Roles__Admin__0='CN=TellTail Admins,OU=Groups,DC=corp,DC=example,DC=com'
Auth__Ldap__Url=ldaps://corp.example.com
Auth__Ldap__BindDn=CN=svc-telltail,OU=Service Accounts,DC=corp,DC=example,DC=com
Auth__Ldap__BindPasswordFile=/run/secrets/ldap-bind-password
Auth__Ldap__SearchBase=DC=corp,DC=example,DC=com
Auth__Ldap__PasswordSignIn=false   # only Windows sign-in: no directory passwords on the form

# Server on Linux without a directory: no groups, and the realms must be listed
Auth__Windows__Realms__0=CORP.EXAMPLE.COM
```

### Service principal name

Browsers ask the domain for a ticket to `HTTP/<host name>`, the host name in the address bar (not a DNS alias's target). That service principal name (SPN) must belong to the account TellTail runs as, and to no other account:

- **TellTail on Windows as a service account** (recommended in a domain): register the SPN on that account, once per name users type:

  ```powershell
  setspn -S HTTP/telltail.corp.example.com CORP\svc-telltail
  setspn -S HTTP/telltail CORP\svc-telltail     # if users type the short name too
  ```

  Run the service as that account (`sc.exe config TellTail obj= CORP\svc-telltail password= ...`, or a group managed service account), and give it write access to the data folder.
- **TellTail on Windows as `NT SERVICE\TellTail`** (the service package's default) on a computer joined to the domain: when users reach it by the computer's own name, the computer account's `HOST/` SPN already covers `HTTP/`, and nothing needs registering. For any other name (an alias), register it on the computer account: `setspn -S HTTP/telltail.corp.example.com CORP\TELLTAIL-SRV$`.

`setspn -Q HTTP/telltail.corp.example.com` shows which account holds it: two accounts holding one SPN break Kerberos for it.

### Keytab (Linux and containers)

Off Windows, TellTail checks tickets with the system's Kerberos library (GSSAPI: `libgssapi-krb5-2` on Debian and Ubuntu, `krb5-libs` on RHEL; in the container image) and the service account's key from a keytab file. Startup fails when the library is missing, and warns when no keytab is found. Create the account and its keytab on a domain controller (`ktpass`, here with AES only):

```powershell
setspn -S HTTP/telltail.corp.example.com CORP\svc-telltail
ktpass -out telltail.keytab -princ HTTP/telltail.corp.example.com@CORP.EXAMPLE.COM `
  -mapUser CORP\svc-telltail -pass * -ptype KRB5_NT_PRINCIPAL -crypto AES256-SHA1
```

(or `msktutil` from a Linux host joined to the domain), then give the server the file, readable only by its user:

- **Linux service:** copy it to `/etc/telltail/telltail.keytab` (owner `telltail`, mode `0400`) and add `KRB5_KTNAME=FILE:/etc/telltail/telltail.keytab` to `/etc/telltail/telltail.env`. Without the variable, the library reads `/etc/krb5.keytab`.
- **Docker:** mount it and point the variable at it: `-v ./telltail.keytab:/etc/telltail/kerberos/telltail.keytab:ro -e KRB5_KTNAME=FILE:/etc/telltail/kerberos/telltail.keytab`.
- **Helm:** keep it in a Secret (`kubectl create secret generic telltail-keytab --from-file=telltail.keytab`) and mount it with `extraVolumes` (`- name: keytab` with `secret: { secretName: telltail-keytab, defaultMode: 0400 }`: with the chart's `fsGroup`, readable by the server's group and no one else) and `extraVolumeMounts` (`- name: keytab` with `mountPath: /etc/telltail/kerberos` and `readOnly: true`), with `KRB5_KTNAME` in `env`.

Resetting the account's password changes its keys: make a new keytab then. Tickets carry no group names off Windows, so map roles there with `LdapGroups`.

### Browsers

Browsers send a Kerberos ticket only to sites they trust for it:

- **Edge, Chrome and other Chromium browsers on Windows, and Internet Options:** add `https://telltail.corp.example.com` to the **Local intranet** zone (Group Policy: *Site to Zone Assignment List*, zone `1`). Chromium browsers on any OS also take the `AuthServerAllowlist` policy (`telltail.corp.example.com`, or `*.corp.example.com`).
- **Firefox:** `network.negotiate-auth.trusted-uris` set to `https://telltail.corp.example.com` (enterprise policy `Authentication` › `SPNEGO`).
- **macOS and Linux clients:** a Kerberos ticket for the domain (`kinit alice@CORP.EXAMPLE.COM`, or logging on with a domain account), and the settings above.

Open TellTail by its host name: an IP address, or a name that has no SPN, gets no Kerberos ticket. A browser that doesn't answer the challenge lands back on the login page, which says how to set it up.

### How it signs in {#windows-sign-in-rules}

- <span id="windows-ntlm"></span>**NTLM:** a browser that can't get a Kerberos ticket may answer with NTLM instead: weaker (no mutual authentication, open to relaying) and refused unless `Auth:Windows:AllowNtlm=true` (startup warns while it is). Unless allowed, only a Kerberos token reaches the handshake: TellTail reads the token first, as the handler would (whitespace in the base64 included), and refuses, with no challenge and no handshake, any token holding an NTLM message (`NTLMSSP`) anywhere, a SPNEGO `NegTokenInit` whose preferred mechanism isn't Kerberos or whose optimistic token isn't a Kerberos AP-REQ, the `NTLM` scheme, and a client's later SPNEGO leg (`NegTokenResp`) unless it carries a Kerberos AP-REQ (the one retry Windows' Kerberos makes after a clock skew error; a browser's Kerberos sign-in otherwise takes one leg). A Kerberos-first SPNEGO token that also lists NTLM does reach the handshake, and a server that can do NTLM (TellTail on Windows) may answer it with a `401 Negotiate` step of its own: that step counts against the rate limit but isn't audited (no one has signed in or been refused yet). If the browser's next leg is then refused, TellTail closes the connection, so the unfinished handshake doesn't fail the connection's next request. Otherwise NTLM's challenge would tell anyone who asks the server's host and domain names and Windows version, and its last leg would check a password against the domain (a way to guess passwords and lock accounts out). A token that isn't well-formed DER is refused too. NTLM that the handshake still shows (it can't, short of a parser mismatch) is refused after it. A refused NTLM sign-in lands on the login page, which explains it. Other protocols are refused.
- <span id="windows-realms"></span>**Realms:** only accounts of `Auth:Windows:Realms` sign in: Kerberos realms such as `CORP.EXAMPLE.COM` exactly as written (realms are case-sensitive), and on a server on Windows NetBIOS domains such as `CORP` (how Windows names accounts) ignoring case. An account of a trusted domain or forest, `alice@PARTNER.EXAMPLE.NET` or `PARTNER\alice`, is refused (and audited), so it can't take the user name `alice`. A Kerberos principal's realm is what follows its last unescaped `@`, and a principal whose name holds an escaped character (`\`) or an `@` (`CORP.EXAMPLE.COM\\alice@EVIL.EXAMPLE.ORG`, enterprise principals) is refused. Unset, it defaults to: with `LdapGroups`, the realm of `Auth:Ldap:SearchBase`'s `DC=` parts upper-cased (`DC=corp,DC=example,DC=com` → `CORP.EXAMPLE.COM`) and, on Windows, the domain the server is joined to; without `LdapGroups`, on Windows, the server's domain, or on a server not joined to one its own local accounts (named after the computer: list it to let a domain member's local accounts in). Off Windows without `LdapGroups`, or with a search base without `DC=` parts, startup asks for it. Startup logs the realms it accepts. List a trusted realm only when its accounts should sign in.
- <span id="windows-groups"></span>**Groups:** a role's values are, on a server on Windows, group SIDs (`S-1-5-21-...-1107`, recommended: they never change) or `DOMAIN\Group` names (`CORP\TellTail Admins`, also built-in ones such as `BUILTIN\Users`), matched against the groups of the user's Windows token (nested groups and the primary group included). A name is looked up as its SID (kept for 10 minutes), only when a role is mapped by name, off the request thread and at most one lookup per name at a time (sign-ins meanwhile wait for it); a name that can't be looked up (none has it, no domain controller answers within `Auth:Windows:GroupLookupTimeout`, 10 seconds by default) refuses the sign-in, and the sign-ins of the next 30 seconds without asking again. With `Auth:Windows:LdapGroups=true`, the user is looked up in the [LDAP](#directory-sign-in-ldap) directory with `Auth:Windows:LdapUserFilter` (as the `Auth:Ldap` service account, without the user's password; `{0}` is the account name, `{1}` the full name), and roles map from that entry's groups, as group DNs (recommended) or group names, exactly as `Auth:Ldap:Roles` does. <span id="windows-entry-binding"></span>The filter finds the entry by name, so before its groups or user are used it must be shown to be the account's: on a server on Windows, its `objectSid` must be the account's SID (so the directory must be Active Directory; a trusted domain's namesake, another SID, is refused whatever realms are accepted); off Windows, its DN's `DC=` parts must spell the principal's realm (`alice@CORP.EXAMPLE.COM` only matches an entry under `DC=corp,DC=example,DC=com`), and an entry whose DN has no `DC=` parts (a search base such as `o=corp`) is refused, as nothing shows which realm it is in. Refusals are audited. `LdapUserFilter` is its own filter: restrictions in `Auth:Ldap:UserFilter` (a group, an OU) don't apply to Windows sign-in, so add them to both. `LdapGroups` needs `Auth:Ldap:Url`, and LDAP password sign-in is on too unless `Auth:Ldap:PasswordSignIn=false`. Startup refuses a value that is neither a SID, a `DOMAIN\Group` name nor (with `LdapGroups`) a directory group, and warns about SIDs or `DOMAIN\Group` names on a server off Windows, where tokens carry neither. A group lookup that fails (a directory that is down, a name that can't be looked up) refuses the sign-in rather than applying `DefaultRole`, so an outage never demotes anyone. Each sign-in records the SIDs of the Windows token (but those that say how the user logged on rather than who they are: `S-1-5-64-*` such as NTLM Authentication, `S-1-18-*`, `S-1-5-5-*`, `S-1-16-*`, the logon types Network, Batch, Interactive, Service and Remote Interactive, This Organization Certificate `S-1-5-65-1`, and the Kerberos claims SIDs `S-1-5-21-0-0-0-496` and `-497`) and, with `LdapGroups`, the DNs of the entry's groups, mapped to a role or not, as the user's groups, which [access policies](/operations/access-policies#groups) can list by SID, by `DOMAIN\Group` name ([looked up as its SID](/operations/access-policies#windows-group-names) when the policy is saved) or by DN (or group name).
- **Linking:** each Windows account is linked to one TellTail user. With `LdapGroups`, by its directory entry (its `objectGUID`, as [LDAP sign-in](#directory-sign-in-ldap) links it): the user is the same whether they sign in with Windows or with their directory password (marked LDAP under **Settings › Users**), and an account deleted and created again under the same name is a new entry, never the old one's user; users who signed in with Windows before `LdapGroups` was on are linked to their entry at their next sign-in (only an entry shown to be the account's, as above, and never a user already linked to another entry). Off Windows, a user linked by principal name before `LdapGroups` was on whose account was deleted and created again in between has nothing to tell the two apart: the new account's entry is linked to the old user at its first sign-in, so disable the TellTail user when deleting the account. Map the same roles in `Auth:Windows:Roles` and `Auth:Ldap:Roles`, as each sign-in applies its own. Without `LdapGroups`, by its SID on Windows (renaming the account keeps its user; SIDs are never reused), else by its Kerberos principal name (`alice@CORP.EXAMPLE.COM`, ignoring case): off Windows without a directory, an account deleted and created again under the same name is the old one's user, so disable the TellTail user when deleting the account. An account unknown to TellTail creates a user with `AutoProvision=true`, named per `UserNameFormat`, else is refused. A name a local user already has is refused (no suffix is added), unless `LinkLocalUsers` links them.
- **Name clashes and `LinkLocalUsers`:** a new account is never signed in as an existing local user, unless `Auth:Windows:LinkLocalUsers=true`: then a local user whose user name equals the account's (per `UserNameFormat`) exactly, ignoring case (ASCII letters only), is linked to it on its first sign-in and their TellTail password is removed. Local Admins, and users already linked to single sign-on, LDAP or another Windows account, are never linked. Turn it on only while moving users whose names are the same person's in the domain.
- **Accounts that never sign in:** anonymous logons, guest accounts (and members of `BUILTIN\Guests` or of their domain's Domain Guests), computer or managed service accounts (names ending in `$`) and service principals (`HTTP/host@REALM`), whatever the settings.
- **Disabling:** disable the user in TellTail to end their sessions and tokens at once; disabling the account in the domain stops new sign-ins only (as soon as its tickets expire, up to 10 hours). Deleting the user isn't enough with `AutoProvision=true`: their next sign-in creates them again. The password [lockout](#sign-in-and-first-run-setup) doesn't apply to Windows sign-in: wrong passwords typed on the form, by anyone, lock the form only, also for a user linked to a directory entry. Admins can set a Windows user's TellTail password, a way in on the password form if Windows sign-in can't be used; except, while LDAP password sign-in is on, for a user linked to a directory entry (with `LdapGroups`), whose password the directory checks. That fallback password is TellTail's alone: disabling the account in the domain doesn't stop it, and with `Auth:Windows:Roles` set the user keeps the role their last Windows sign-in applied (taking them out of a group changes it at their next Windows sign-in, which may never come). For a leaver, disable the TellTail user. A TellTail password set while `Auth:Ldap:PasswordSignIn=false` stays unused while it is turned back on (the directory checks the password then), and works again if it is turned off later: remove it (**Settings › Users**) when it is no longer needed.
- **Automatic sign-in:** with `Auth:Windows:AutoSignIn=true`, opening the login page starts Windows sign-in once, without a click. It never loops: it doesn't start again after a failed or refused attempt (the page shows the error and the button), nor in a tab where the user signed out, until they click the button. A browser off the domain that trusts the site for Negotiate (in its intranet zone or allowlist) may show its own user name and password prompt instead; cancelling it lands on the login page. Turn it on only where most users are on the domain.
- **Login CSRF:** the sign-in is a top-level `GET` the browser makes with its own Windows credentials, so another site can at most sign a browser in as its own Windows user, never as someone else; the page to return to is only ever one of TellTail's own, and the sign-in cookie keeps `SameSite=Strict`.
- **Rate limit:** Windows sign-in has its own rate limit, apart from password sign-in's, with the same [two tiers](#sign-in-rate-limits): three times `Auth:LoginAttemptsPerMinute` per client address (30 a minute by default; a Kerberos sign-in takes two requests, an NTLM one three), and ten times that per IPv6 /64. Every step of a handshake counts, failed ones included, so a client sending bad tokens gets no more audit entries or log lines than that. Over it, the browser lands on the login page, which says to try again in a minute.
- **Reverse proxies and load balancers:** a proxy in front must pass the `Authorization` and `WWW-Authenticate` headers through. Kerberos takes one request. NTLM takes two on the same connection, so through a proxy each client connection needs its own connection to TellTail for the whole handshake (connection affinity), which a proxy that pools its upstream connections doesn't give: use Kerberos, or a proxy that passes connections through. TellTail keeps no authentication on a connection after the handshake, so a pooled connection never carries one user's sign-in to another's request. In scaled mode, the sticky cookie also keeps the browser on one node. Without forwarded headers (`ASPNETCORE_FORWARDEDHEADERS_ENABLED=true`, see [HTTPS](#https)), TellTail sees every client at the proxy's address, so the whole organisation gets a single client's sign-in allowance, for Windows, SAML and password sign-in alike: turn them on, or raise `Auth:LoginAttemptsPerMinute`.
- **HTTP/2 and HTTP/3:** Negotiate authenticates a connection, and those share one between requests, so it works over HTTP/1.1 only. Over HTTP/2 or HTTP/3, the login path resets the request with the code that asks the browser to retry it over HTTP/1.1 (`HTTP_1_1_REQUIRED`, `H3_VERSION_FALLBACK`), which browsers do by themselves. Browsers may then use HTTP/1.1 for all of TellTail for a while, which is harmless. A proxy that speaks HTTP/2 to TellTail must use HTTP/1.1 for `/api/auth/windows/login`.
- Windows sign-in is refused until setup has created the first Admin. Sign-ins and refusals (with the reason), provisioning, linking and role changes are recorded in the audit log.

## Redaction and parsing pipelines

[Redaction](/ingest/redaction) masks or drops properties by name, after the [parsing pipelines](/ingest/pipelines) run. Two things follow for Admins who edit pipelines:

- Built-ins (`@Message`, `@Exception`, `@Service`, ...) are never redacted by name.
- A pipeline that renames or copies a property moves its value out of the rules that match its name: renaming `password` to `pw`, or copying `api_token` into `@Message`, stores the secret unredacted.

Saving such a pipeline warns about it (the default rules, and for a key's pipeline the key's rules over them, are checked), but doesn't stop it. See [Pipelines and redaction](/ingest/pipelines#pipelines-and-redaction).

## Audit log

Every change is recorded in an append-only audit log: who (a user; anonymous for failed sign-ins; the server itself for OIDC, LDAP and SAML provisioning, linking and role mapping), what, the target, the outcome, when, and the client IP and user agent. Passwords, tokens and key hashes are never recorded. Recorded actions:

- Sign-in: `auth.setup`, `auth.login` (including failures: wrong password, locked out, disabled, unknown user, a user without a TellTail password; LDAP and SAML sign-ins say `LDAP` or `SAML` and why one was refused), `auth.logout`
- Users: `user.create`, `user.role_change`, `user.disable`, `user.enable`, `user.password_reset`, `user.delete`, `user.link` (an OIDC or SAML identity or directory account linked to a user), `user.groups_change` (the groups a sign-in recorded for a user changed: how many were added and removed, and their names)
- Access policies: `access_policy.create`, `access_policy.update`, `access_policy.delete` (the policy's name, whether it filters, what it hides, the roles it applies to, how many groups (an update: the groups added and removed, by name), and how many users and keys; never the filter, whose values the log shouldn't hold)
- Access tokens: `access_token.create`, `access_token.revoke` (the token's name and expiry; never the token)
- API keys and settings: `apikey.create`, `apikey.revoke`, `apikey.redaction_update`, `redaction.update`, `apikey.ingest_filter_update`, `ingest_filter.update`, `apikey.pipeline_update`, `pipeline.update`, `retention.update`, `retention.run`
- Alerts, channels, dashboards, signals, computed fields, rollups: `alert.create`, `alert.update`, `alert.mute`, `alert.unmute`, `alert.group_mute`, `alert.group_unmute`, `alert.group_delete`, `alert.delete`, `alert.test`, `channel.create`, `channel.update`, `channel.delete`, `channel.test`, `dashboard.create`, `dashboard.update`, `dashboard.delete`, `signal.create`, `signal.update`, `signal.delete`, `computed_field.create`, `computed_field.update`, `computed_field.delete`, `rollup.create`, `rollup.update`, `rollup.delete`, `rollup.rebuild`
- Pinned events: `event.pin`, `event.unpin` (the event's id, level and time; not its message or the note)
- Error groups: `error_group.status` (the group's exception type and fingerprint and the new status, with an ignore's end; never the error's message)
- Query history: `query_history.clear` (how many queries and of which kinds; not the queries). Running a query and recording it in your history aren't audited.
- Storage migration: `storage.migration_test`, `storage.migration_start`, `storage.migration_pause`, `storage.migration_resume`, `storage.cutover`
- Event forwarding: `forwarding.create`, `forwarding.update`, `forwarding.delete`, `forwarding.test` (the output's name, kind and which settings changed; never its URL, API key or filter)
- Assistant: `assistant.update` (what changed: on or off, provider, the URL's host, model, whether the API key was set, changed or removed, data sharing; never the key), `assistant.explain` (the event or trace sent to the model endpoint, how many characters and to which host; failure when no answer came back)
- Plugins: `plugin_instance.create`, `plugin_instance.update`, `plugin_instance.delete`, `plugin_instance.restart` (the instance's name and plugin, and which settings changed; never their values)
- Tenants, where a super-admin acted on this one: `tenant.rename`, `tenant.disable`, `tenant.enable`, and `user.create` for an Admin they added, by `super-admin <name>`. The [console](/operations/tenants#super-admins) has an audit log of its own: `super_admin.login`, `super_admin.logout`, `super_admin.create`, `super_admin.delete`, `super_admin.password_reset`, `super_admin.two_factor_enable`, `super_admin.two_factor_disable`, `super_admin.two_factor_reset`, `super_admin.recovery_codes`, `super_admin_token.create`, `super_admin_token.revoke`, `tenant.create`, `tenant.adopt`, `tenant.migrate`, `tenant.rename`, `tenant.disable`, `tenant.enable`, `tenant.delete`, `tenant.admin_create`

Admins browse it under **Settings › Audit log**, filtering by action, actor, target, outcome and time, or via `GET /api/audit`. Entries are kept 365 days by default ([Retention](/operations/retention)).
