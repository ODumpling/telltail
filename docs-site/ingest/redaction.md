# Redaction

Redaction rules mask or drop properties whose **names** look secret before anything is stored, for every ingest format (CLEF, JSON, OTLP logs, spans and metrics). Live tail sees the redacted events too. Rules apply to event, span and metric data point attributes (span events and links included) and to resource attributes.

Admins edit them under **Settings › Redaction** (default rules) and per API key under **Settings › API keys**.

## Rules

A rule is a name pattern and an action:

- **Pattern**: a glob matched case-insensitively against the whole name: `*` is any run of characters, `?` one character. It is checked against top-level properties, keys nested at any depth inside object and array values, and resource attribute keys (`k8s.secret.token`).
- **Action**:
  - `mask`: the value becomes `[REDACTED]`; the property stays.
  - `drop`: the property is removed.
  - `keep`: leave it alone (API key rules only), to exempt a name from the default rules.

When several rules match a name the strictest wins: `drop`, then `mask`, then `keep`.

A masked or dropped string or number value is also scrubbed wherever it appears in the event's message, template, exception, other top-level string properties and resource values, and a message rendered from properties is re-rendered from its template. Values shorter than 3 characters are masked or dropped but not scrubbed from text: replacing every `1` or `ok` in a message would mangle unrelated text. The service and environment copied from a redacted `service.name` or `deployment.environment(.name)` resource attribute are masked or dropped with it, whatever their length.

## Default rules

A new server masks these names:

```
*password*  *passwd*  pwd  *secret*  *token  *authorization*  *cookie*  *api?key*  *apikey*
*credential*  *private?key*  *privatekey*  *connection?string*  *connectionstring*
*card?number*  *cardnumber*  cvv
```

Settings › Redaction can edit, remove or restore them. Changes apply to new events within about 10 seconds; stored events are not rewritten.

## Per-key rules

An API key's own rules run first and override the defaults for the names they match. For example, a key for a service that logs a harmless `CookieConsent` property can add `cookieconsent` → `keep`; the default `*cookie*` rule then leaves it alone for that key only.

## Limits

At most 200 rules per list, patterns up to 200 characters.

## API

```http
GET /api/redaction
PUT /api/redaction                { "rules": [ { "pattern": "*ssn*", "action": "mask" } ] }
PUT /api/apikeys/{id}/redaction   { "rules": [ { "pattern": "cookieconsent", "action": "keep" } ] }
```

All three are Admin only and audited.
