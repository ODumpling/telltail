# Quick start

Run TellTail in Docker, send it an event and find it again. You need Docker and `git`; nothing else.

## 1. Build and start the server

There is no published image yet, so build it from the repository (the first build downloads the .NET and Node images and takes a few minutes; later builds are cached):

```sh
git clone https://github.com/ODumpling/telltail.git
cd telltail
docker build -t telltail .
docker run -d --name telltail -p 5341:80 -p 4317:4317 -v telltail:/data telltail
```

- Port `5341` is the web UI, the HTTP API and HTTP ingest (the container listens on port 80).
- Port `4317` is OpenTelemetry gRPC ingest.
- Everything TellTail stores lives in the `telltail` volume, mounted at `/data`.

Check that it is up:

```sh
curl http://localhost:5341/health/ready
# Healthy
```

## 2. Create the admin account

Setup needs the one-time **setup token** the server prints in its log while it has no users:

```sh
docker logs telltail 2>&1 | grep "Setup token"
# ... TellTail isn't set up yet: open it in a browser and create the admin. Setup token: 7KQ2...
```

Open <http://localhost:5341>. The first visit shows **Welcome to TellTail**: paste the setup token, pick a user name and a password (at least 12 characters) and choose **Create admin account**. This works once; after that the page is a normal sign-in. (The page warns that plain HTTP is unencrypted; that's fine on `localhost`. See [HTTPS](/operations/security#https) before using it over a network.)

## 3. Create an API key

Ingest needs an API key. Go to **Settings › API keys**, give the key a title (for example `quick start`), keep **Ingest events** ticked and create it. Copy the token now: it starts with `tt_` and is shown only once.

```sh
export TELLTAIL_KEY=tt_...   # the token you just copied
```

## 4. Send an event

One event in CLEF, the compact JSON format many structured logging libraries emit:

```sh
curl -X POST http://localhost:5341/ingest/clef \
  -H "Authorization: Bearer $TELLTAIL_KEY" \
  --data-binary '{"@t":"2026-12-03T10:00:00Z","@l":"Error","@mt":"Payment {OrderId} failed after {Elapsed} ms","OrderId":"A-17","Elapsed":812}'
```

The response says how many events were stored:

```json
{"MinimumLevelAccepted":null,"ingested":1,"rejected":0,"errors":[]}
```

`@t` is when the event happened. Events shows all time until you pick a range, so the example timestamp is fine.

## 5. Find it

Open **Events**. The event is in the list, rendered as `Payment A-17 failed after 812 ms`. Click it to see its properties. Type a filter in the query box and press Enter:

```tql
@Level = 'Error' and Elapsed > 500
```

Then try an aggregate, which draws a chart:

```tql
select count(*) group by time(1h), @Level
```

## Next steps

- [Send logs from your application](/ingest/examples) with OpenTelemetry or a CLEF-capable logging library.
- Learn the [query language](/query/reference).
- Pick an [install method](/guide/install) for a long-running server, and read [Security](/operations/security) before exposing it.

To remove the quick-start server and its data: `docker rm -f telltail && docker volume rm telltail`.
