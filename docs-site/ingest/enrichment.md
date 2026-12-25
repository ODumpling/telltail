# Enrichment

Three [parsing pipeline](/ingest/pipelines) processors add what an event doesn't say itself, as it arrives:

| Type | What it does | Settings |
| --- | --- | --- |
| [`geoip`](#ip-geolocation-geoip) | Looks an IP address up in local GeoIP databases: country, region, city, location, network | `field`, `target` (default the field's name + `_geo`) |
| [`useragent`](#user-agents-useragent) | Parses a `User-Agent` header: browser, operating system, device | `field`, `target` (default the field's name + `_ua`) |
| [`lookup`](#lookup-tables-lookup) | Copies the columns of an uploaded table's matching row into attributes | `field`, `table`, `keyColumn`, `columns`, `prefix`, `ignoreCase` |

They are processors like the others: they take a condition, run in order, show what they did in the **Test** pane, are counted in the [pipeline metrics](/ingest/pipelines#metrics) and share the pipelines' time budget. They never call out to the network: every lookup is in memory on the node that ingests the event. When what they look things up in is missing (no GeoIP database, a table that isn't there), they do nothing; ingest never fails because of them.

`geoip` and `useragent` store one **object** attribute (`target`), holding only what is known; query its keys with a dotted path: `client_geo.country_code = 'NO'`, `group by user_agent_ua.browser`. Run them after the processors that extract their field (an `extract` with `%{ip:client}`, a `json` that sets `user_agent`). An existing attribute named `target` is replaced, as `json` with a target does.

## IP geolocation (geoip)

```json
{ "type": "geoip", "field": "client" }
```

On `{"client": "81.2.69.160:51234"}` this sets something like (the values depend on the database):

```json
"client_geo": {
  "country_code": "GB", "country": "United Kingdom", "region_code": "ENG", "region": "England",
  "city": "London", "latitude": 51.5142, "longitude": -0.0931, "asn": 20712, "as_org": "Andrews & Arnold Ltd"
}
```

| Key | From | |
| --- | --- | --- |
| `country_code`, `country` | City or country database | ISO 3166-1 code, English name |
| `region_code`, `region` | City database | The first subdivision (state, province, ...) |
| `city` | City database | English name |
| `latitude`, `longitude` | City database | Approximate: a city's or a region's centre, not the client's |
| `asn`, `as_org` | ASN database | Autonomous system number (a number) and its organisation |

The field may hold an IPv4 or IPv6 address, with a port (0 to 65535) or without: `203.0.113.9`, `203.0.113.9:443`, `2001:db8::1`, `[2001:db8::1]:443`. An IPv4 address is four decimal numbers from 0 to 255; leading zeros don't make them octal (`010.001.002.003` is `10.1.2.3`), and shorthand such as `127.1` or `0x7f.0.0.1` isn't an address. IPv4-mapped IPv6 addresses (`::ffff:203.0.113.9`) are read as IPv4. A comma-separated list, as an `X-Forwarded-For` header holds (`203.0.113.9, 10.0.0.1`), is read as its first entry: the client as the proxies report it (which the client can make up, unless your proxy replaces the header). Text that isn't an address fails the processor (`not an IP address`): give it a condition, or set **ignore failure**, when the field isn't always one.

**Private, loopback and reserved addresses** produce nothing and aren't looked up: `10.0.0.0/8`, `172.16.0.0/12`, `192.168.0.0/16`, `127.0.0.0/8`, `100.64.0.0/10`, link-local, multicast, documentation and benchmarking ranges, and their IPv6 counterparts (`fc00::/7`, `fe80::/10`, `::1`, `2001:db8::/32`, ...). Nor does an address the databases don't know.

### Databases

TellTail bundles no GeoIP data. Download MaxMind DB (`.mmdb`) files and point the server at them:

| Setting | Database |
| --- | --- |
| `Enrichment:GeoIp:CityDatabase` | A city database (country, region, city, location). A country database works too: it gives the country only |
| `Enrichment:GeoIp:AsnDatabase` | An ASN database (network number and organisation) |
| `Enrichment:GeoIp:CheckInterval` | How often the files are checked for changes (default `00:01:00`) |

Paths are relative to the data folder (`Storage:DataPath`), or absolute. Either database may be left out: with only an ASN database, events get `asn` and `as_org`.

Free databases in this format:

- **GeoLite2** City, Country and ASN, from MaxMind: they need a free account and a license key, and their license asks you to keep them up to date. MaxMind's `geoipupdate` tool downloads and updates them.
- **DB-IP Lite** (IP to City Lite, IP to Country Lite, IP to ASN Lite), from DB-IP: monthly downloads without an account, under the Creative Commons Attribution 4.0 license, which asks you to credit DB-IP where you show the data.

Commercial versions of both are more accurate and use the same format.

```bash
# Docker: put the files in the data volume
docker run -p 5341:80 -v telltail:/data \
  -e Enrichment__GeoIp__CityDatabase=geoip/GeoLite2-City.mmdb \
  -e Enrichment__GeoIp__AsnDatabase=geoip/GeoLite2-ASN.mmdb telltail
```

The databases are read into memory (a city database takes 50 to 130 MB). Every `CheckInterval` the server checks each file's size and modification time and reads a changed file again, so a cron job or `geoipupdate` can replace it in place, with no restart; write the new file next to it and rename it over the old one. A file that doesn't read (half written, or not a database) is logged and the one read before stays in use. In a cluster, each node reads its own files: give every node the same ones.

Without a database, a `geoip` processor can still be saved: saving and the test warn that it does nothing on this server, and the server logs it once. Likewise when a configured file isn't there or doesn't read: the warning names the setting and why. A file of the other kind (an ASN database set as `CityDatabase`, or a city or country one as `AsnDatabase`, told by the type the file records) loads but finds nothing for that setting: saving warns, and the server logs it when it loads the file. A lookup that fails (a damaged file) finds nothing and is logged once for each file loaded.

## User agents (useragent)

```json
{ "type": "useragent", "field": "user_agent", "target": "client" }
```

On `Mozilla/5.0 (iPhone; CPU iPhone OS 17_5 like Mac OS X) AppleWebKit/605.1.15 (KHTML, like Gecko) Version/17.5 Mobile/15E148 Safari/604.1` this sets:

```json
"client": {
  "browser": "Mobile Safari", "browser_version": "17.5", "os": "iOS", "os_version": "17.5",
  "device_type": "mobile", "device_brand": "Apple", "device_model": "iPhone"
}
```

| Key | |
| --- | --- |
| `browser`, `browser_version` | `Chrome` `131.0.0`, `Firefox` `133.0`, `curl` `8.5.0`, `Googlebot` `2.1`, ... |
| `os`, `os_version` | `Windows` `10`, `Mac OS X` `14.5`, `iOS` `17.5`, `Android` `14`, `Linux`, ... |
| `device_type` | `desktop`, `mobile`, `tablet`, `tv` or `bot` |
| `device_brand`, `device_model` | `Apple` `iPhone`, `Samsung` `SM-S918B`, `Apple` `Mac`, ... when the user agent names them (never for bots; most Windows and Linux browsers and reduced Android user agents name none) |

Parsing uses the community-maintained [ua-parser](https://github.com/ua-parser/uap-core) regular expressions (the UAParser.Core library, Apache 2.0 licensed), which ship with the server; an upgrade brings newer ones. `device_type` is worked out from the device and system: crawlers are `bot`; televisions and streaming sticks `tv` (smart TVs such as Samsung's Tizen and LG's webOS, Fire TV, Android TV, Apple TV, Roku, Chromecast); iPads and other Android devices without `Mobile` `tablet`; phones and other mobile systems `mobile`; and Windows, macOS, Linux and ChromeOS `desktop`. It is left out when it can't be told. Since Chrome 110, Android browsers send a reduced user agent that names every device `K` (`Linux; Android 10; K`): that isn't a model, so `device_model` is left out. What isn't known is left out (an empty object isn't stored, so a missing `target` means nothing was recognised).

Only the first 1,024 characters are parsed. Each node keeps the last 10,000 distinct user agents it parsed, so repeated ones cost almost nothing; a new one takes tens of microseconds, and events carrying the same new one at once share its parse. The processor never fails. Each pattern has a 50 ms limit, which a very busy server can reach on an ordinary string, and the parser then treats that pattern as not matching without saying so: the part it would have read comes out unknown, or from a later, broader pattern. So a parse that took at least half the limit and left the browser, system or device unrecognized may have run out of time: what it recognized is stored on that event, but the result isn't kept. A slow parse that recognized all three is kept as usual, because every part was recognized. Such a string is parsed again on its next sighting at least 5 seconds later, and until then events carrying it get what that parse recognized; a string the parser fails on stores nothing until then. While it keeps failing (a hostile string), the wait doubles after each try, up to a minute. Desktop browsers (their device is unknown), crawlers (their system is) and command-line clients never have all three recognized, so on a slow server they are parsed again every few seconds, keeping their fields meanwhile. Each node remembers up to 10,000 such strings; one pushed out of that list by newer ones is parsed again on its next sighting. The server logs a warning the first time a string's parse is slow and incomplete twice in a row, and another the first time a parse fails.

## Lookup tables (lookup)

A lookup table is a CSV file uploaded under **Settings › Lookup tables**: the first row names the columns, and each row after it maps a key to values. A `lookup` processor finds the row whose `keyColumn` equals the field's value and copies the row's other columns into attributes.

With this table, named `services`:

```csv
service,team,owner,tier
billing,payments,ada@example.com,1
web,frontend,grace@example.com,2
```

the processor

```json
{ "type": "lookup", "field": "@Service", "table": "services", "keyColumn": "service", "columns": ["team", "tier"], "prefix": "svc_" }
```

adds `svc_team = "payments"` and `svc_tier = "1"` to events from `billing`. Without `columns`, every column but the key column is copied; `prefix` is put before each column's name (so it can't start with `@`, and neither can a column's name: a lookup never sets built-in properties). Values are text, as in the file. An empty cell sets nothing, and a column copied over an existing attribute replaces it.

- The field's value is read as text (a number as written: `200`). It must equal the key exactly, or ignoring case with `ignoreCase`. Empty keys never match.
- When several rows have the same key, the **first** one is used. Saving a pipeline (and the test) warns about a table with repeated keys, saying how many rows can never match.
- A value no row has, or a missing field, does nothing; the processor never fails.
- Saving a pipeline refuses (`400`) a `lookup` whose table, key column or columns aren't there: upload the table first.

Queries can look tables up too, as they run, without changing the events: a [piped query](/query/reference#piped-queries)'s `lookup` stage joins a table's rows to the events it reads (`@Level = 'Error' | lookup services on service = @Service | stats count(*) by team`). It reads the table as it is when the query runs (on any node), compares text exactly, or ignoring case with `ci` (a number by its [`to_text()`](/query/reference#functions)), and takes tables of up to 10,000 rows and 1 MB. Anyone who can run queries, a read API key included, can read a table's rows that way, though only admins can list, download or change tables.

### Uploading tables

Admins upload, replace, download and delete tables under **Settings › Lookup tables**, which also shows each table's columns, size, first rows and the pipelines that use it. Names are 1 to 64 lower-case letters, digits, `-` and `_`, starting with a letter or digit; pipelines refer to a table by name, so it can't be renamed (upload it under the new name, change the pipelines, then delete the old one).

The file is UTF-8 CSV ([RFC 4180](https://www.rfc-editor.org/rfc/rfc4180)): cells separated by commas and rows by line breaks (`\n`, `\r\n` or `\r`). A cell in double quotes can hold commas, line breaks and quotes (doubled: `""`); white space around a quoted cell's quotes is ignored, white space in a plain cell is kept. Column names are trimmed and must be unique, not empty, and not start with `@`. A leading byte order mark and blank lines are skipped. A row with fewer cells than the header gets empty ones; a row with more is refused. An upload that isn't a valid table is refused with the line that's wrong.

| Limit | |
| --- | --- |
| One table | 10 MiB, 200,000 rows, 64 columns, 4,000 characters per cell, 200 per column name |
| All tables | 100 tables, 50 MiB together |

Every node holds the tables pipelines use in memory (a table no `lookup` processor names stays in the metadata database only), which is why their total is capped. A table takes about its file's size in memory, plus an index for each key column `lookup` processors use it by (counting `ignoreCase` on and off apart) of at most 5⅓ bytes per row with a key: from about the file's size for wide tables to about 2.4 times it for a table of nothing but short unique keys. With one key column per table, the 50 MiB of tables take at most about 125 MB on each node, and usually little more than 50 MiB. Cells are read out of the file's bytes when a row matches, so a lookup costs a hash of the key and the cells it copies.

What counts toward that bound: the files of the tables saved pipelines use, and one index per (key column, `ignoreCase`) pair their `lookup` processors use; an index (or a table) no saved pipeline uses any more is kept for 20 seconds after a refresh first finds it unused, for the batches still running the pipeline from before the change, and then dropped, so it counts toward the bound for that long. A pipeline's **Test** and the warnings a save or test gives (repeated keys) work on a temporary view of the table: an index they need that the saved pipelines don't is built for that request and freed after it, never kept with the table. A table no pipeline uses, read for a test or a save's warnings, is kept for a minute for the next one (at most two such tables, without indexes, dropped once a minute old even if no refresh runs): up to another 20 MiB for that minute.

- **Replacing** a table takes effect at once on the node that saves it, and within about 10 seconds on the others; events stored before keep the values they were given. A replacement that lacks a column a pipeline's `lookup` names (its key column, or one in `columns`) is refused (`409`, naming the pipelines): change those processors first.
- **Deleting** a table a pipeline uses is refused (`409`, naming each pipeline and processor). Remove or change those processors first.
- Uploads, deletes and pipeline saves run one at a time, also across nodes, so a pipeline can't start using a table while it's being deleted, nor two uploads together pass the limits on all tables.
- Ingest never reads, parses or indexes a table. It waits for the tables only after startup, until they are first read or 5 seconds after the first events that wait (one deadline for all: after it, no events wait, and a warning is logged once; they go through without lookups until the tables are read). Each node checks the tables' versions in the background, at most every 10 seconds while events go through a `lookup`, and reads and indexes a changed table there, while events keep using the one held. Each node caches the pipelines on a 10-second timer of their own, so a changed key column or table reaches a node's tables and its pipelines at different moments:
  - On the node that saves the pipeline, the tables and indexes its lookups use are read and built before the save commits, so the new pipeline never runs there without them; those of the pipeline it replaces are kept for the batches still running that one.
  - On another node whose tables refresh first, the new key column (or table) is indexed before its pipelines reload, and the old one is kept for 20 seconds after that refresh, longer than the old pipeline stays cached: no lookups are lost.
  - On another node whose pipelines reload first, a `lookup` by a table, or a key column of it, the node doesn't hold an index for yet does nothing for that event, logs that once, and starts the refresh that builds it, usually within a second: lookups by the new column are lost on that node for about that long. A miss a refresh couldn't serve (no saved pipeline uses that column any more) starts no other for 10 seconds, and while the metadata store is unavailable no miss refreshes more often than every 10 seconds.

Lookup tables are stored in the metadata database and are part of [metadata backups](/operations/backup). The audit log records uploads, replacements and deletions with the table's name and shape (columns, rows, size), never its contents.

## Enrichment and redaction

[Redaction](/ingest/redaction) runs after the pipelines and matches properties by name, so it doesn't reach what an enrichment processor derives from a redacted field. When the field is one the redaction rules mask or drop and no rule matches what is derived from it, saving the pipeline (and the test) says so on that processor:

- `lookup`: a **warning** that the looked-up columns are stored unredacted, naming them. A table keyed by a redacted field (a user id) usually holds more about that person (an email, a name): add rules for those columns, or don't look that field up.
- `geoip` and `useragent`: a **note** that the approximate location and network, or the browser, system and device, are stored (naming the target). Masking the address or the header while keeping a coarse location or the browser is a common privacy setup, so nothing is asked of you; add a rule for the target if you don't want it kept.

## API

```http
GET    /api/lookup-tables                    [{ name, columns, rows, bytes, createdAt, updatedAt, usedBy: [{ keyId, keyTitle, index }] }]
GET    /api/lookup-tables/{name}             the same for one table, with preview: its first 20 rows
GET    /api/lookup-tables/{name}/csv         the CSV file
PUT    /api/lookup-tables/{name}             the CSV file, as the body or as the multipart file "file"
DELETE /api/lookup-tables/{name}
```

All are Admin only. `PUT` answers `201` with the table when it adds one and `200` when it replaces one; a file that isn't a valid table gets `400` with the reason under `errors.file` (a bad name under `errors.name`), one over 10 MiB `413`, and one past the limits on all tables, or a replacement that drops a column in use, `409`. `DELETE` answers `204`, or `409` while a pipeline uses the table. In `usedBy`, `keyId` is null for the global pipeline, and `index` is the processor's position.

```bash
curl -X PUT http://localhost:5341/api/lookup-tables/services \
  -H "Authorization: Bearer $TOKEN" -H "Content-Type: text/csv" --data-binary @services.csv
```
