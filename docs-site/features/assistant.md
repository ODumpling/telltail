# Assistant

The assistant connects TellTail to a language model you choose, so people who don't know TQL yet can ask for what they want in plain words, and anyone can get an unfamiliar event, trace or query error explained.

- **Ask** in the query box (Events and Traces): describe what you're looking for, and the assistant writes the query. It is shown to you to check and edit; nothing runs until you accept it and run it.
- **Explain this error** under a query that doesn't parse: why, and a corrected query.
- **Explain** in an event's details and on a trace's page: what happened, the likely cause and what to look at next. Only when an Admin has turned on data sharing.

It is **off by default**. Nothing is sent anywhere until an Admin sets up an endpoint and turns it on, and no stored event or span data is sent until they also turn on data sharing.

## Set it up

**Settings › Assistant** (Admins) takes the endpoint:

| Setting | Meaning |
| --- | --- |
| **Provider** | **Chat completions (OpenAI-compatible)**: the chat completions API that most self-hosted model servers and many hosted services offer (`POST <base URL>/chat/completions`). **Anthropic**: the Anthropic Messages API (`POST <base URL>/v1/messages`) |
| **Base URL** | For chat completions, up to and including the version, such as `http://models:8000/v1`. For Anthropic, leave it empty for `https://api.anthropic.com`, or set a gateway's address |
| **Model** | The model name the endpoint serves. For Anthropic, empty uses `claude-opus-5-5` |
| **API key** | Sent as `Authorization: Bearer <key>` (chat completions) or `x-api-key` (Anthropic): printable ASCII, no spaces. Optional for chat completions servers that don't check one. Write-only: it is never shown again, returned by the API or written to the audit log |
| **Turn on the assistant** | Shows **Ask** and **Explain this error** to everyone who can search |
| **Share event and trace data** | Shows **Explain** on events and traces. See [What is sent](#what-is-sent) |

The key only ever goes to the address it was entered for: changing the provider or the scheme, host or port requests go to needs it entered again (or removed). An empty base URL counts as the provider's default address, so removing a gateway's URL for Anthropic (which then sends to `https://api.anthropic.com`) needs the key again too. The base URL can't hold a user name (nothing before an `@` in the address, even empty).

If another Admin saves the settings while you have them open, your save is refused (`409`) rather than mixed with theirs: reload them and make your changes again.

### Self-hosted models

Any server with a chat completions API works. Common base URLs:

| Server | Base URL |
| --- | --- |
| vLLM | `http://<host>:8000/v1` |
| llama.cpp server | `http://<host>:8080/v1` |
| Ollama | `http://<host>:11434/v1` |
| LM Studio | `http://<host>:1234/v1` |

Pick a model that is good at following instructions and writing code; small models write invalid queries more often (the assistant checks every query, see below). Models that write their reasoning in `<think>` tags are fine: the reasoning is dropped. Answers sent as a list of text parts are read too.

The output cap (`Assistant:MaxOutputTokens`) is sent as `max_tokens`. Some hosted reasoning models take only `max_completion_tokens`: when an endpoint answers `400` saying `max_tokens` isn't supported (`code: unsupported_parameter`, "unsupported" or "not supported" in the message, or a message that names `max_completion_tokens`), the request is sent again once with `max_completion_tokens`; if that is answered, the URL and model get it from then on (until the server restarts). A `400` that refuses the cap's value instead (more than the model can write) isn't retried: the user is told that an Admin can lower `Assistant:MaxOutputTokens`.

The server makes the requests, so they follow the same address rules as alert webhooks, checked on every connection: private networks are allowed, but a model server on the **same host** (`localhost`, `127.0.0.1`) needs `Assistant:AllowLoopback=true`, and link-local and cloud metadata addresses are always blocked unless listed in `Assistant:AllowedNetworks`. Redirects aren't followed and proxies aren't used. When an address is blocked, users see only that the endpoint can't be reached; the reason (the address and the setting to change) is in the server log. See the [configuration reference](/reference/configuration#assistant).

### Hosted models

For Anthropic, choose **Anthropic**, leave the base URL empty and paste an API key from the Claude Console. Requests:

- use API version `2026-10-21` to `https://api.anthropic.com`, and `2023-06-01` to any other base URL (a gateway, or a platform in front of models that don't take the newer version). The requests use nothing the two versions treat differently.
- set no thinking or sampling settings, and ask for `low` effort for questions and query errors (a short answer, where speed matters most) and `medium` for explaining an event or trace. Effort is sent only to Claude 4.6 and later models; older ones (`claude-haiku-4-5`, for example) don't take it.
- for questions, ask for JSON matching a schema.
- mark the fixed part of the prompt (the TQL reference, in questions and query-error explanations) for the API's prompt cache. The explain prompt is too short to be cached, so it isn't marked. A cache entry lasts five minutes and writing one costs more than sending the prompt uncached, so with sparse traffic (a few questions an hour) caching costs a little more than it saves; it pays off when people ask several questions within a few minutes.
- with the current Claude models (`claude-opus-5-5`, `claude-sonnet-5-5`, ...) and only to `https://api.anthropic.com`, opt into the server-side fallback: a request a safety classifier declines is retried on a fallback model by the API itself. Gateways don't get it, since only the Claude API has it.

Other hosted services with a chat completions API work as **Chat completions** with their base URL, model and key.

## What is sent

| Feature | Sent to the endpoint | Never sent |
| --- | --- | --- |
| **Ask** | Your question; the query in the box; the page (Events or Traces); up to `Assistant:MaxPropertyNames` property and resource attribute **names** seen in recent events (not their values), and the names of computed fields; a fixed TQL reference | Event, span or metric data |
| **Explain this error** | The query and the parser's error message; the fixed TQL reference | Anything else |
| **Explain** (data sharing on) | The one event (message, template, level, exception, service, environment, trace and span ids, properties, resource attributes) or the trace's spans (names, services, kinds, statuses, timings, ids, attributes, span events), **after redaction**, shortened to `Assistant:MaxExplainCharacters` | Other events; anything when data sharing is off |

Before an event or trace is sent, the current [default redaction rules](/ingest/redaction) are applied again, so a rule added after the data was stored applies too: matching properties are masked or dropped, and their values are scrubbed from the message, exception and other text. Long values are shortened; a trace that doesn't fit keeps its root span and failed spans first, then the earliest others, and says how many it left out.

Each explanation is in the [audit log](/operations/security#audit-log) as `assistant.explain`, with the event or trace id, how much was sent and where (the host); one that failed, timed out or that the user left before the answer came is recorded as a failure (the data may have been sent). Questions and query-error explanations aren't audited, since they send no stored data. Settings changes are audited as `assistant.update` (the host, never the key).

### Privacy notes

- A hosted endpoint is a third party: what it keeps, and whether it trains on what you send, is set by your agreement with that provider. A self-hosted model keeps everything on your network.
- Redaction only covers what its rules name. Before turning on data sharing, check that the rules cover what must not leave (see [Redaction](/ingest/redaction)), and add rules for anything sensitive that is stored under other names.
- Questions are sent as typed: don't paste secrets into them.
- Explanations are generated text, and can be wrong. The assistant never runs a query on its own.

## Queries are checked

Every query the model writes is parsed with TellTail's own TQL parser before you see it: on Events as a filter or a `select` query (with your computed fields), on Traces as a span filter. One that doesn't parse goes back to the model once, with the parser's error; if the second answer doesn't parse either, you get an error rather than a broken query. A query that parses can still not be what you meant: read it, and its one-line explanation, before running it.

## Limits

- **Cost:** each user gets `Assistant:RequestsPerHour` requests per hour (default 60, counted per node); a question counts once, even when the model is asked a second time. Explaining an event or trace that isn't found doesn't count. Answers are capped at `Assistant:MaxOutputTokens` tokens, and each request at `Assistant:Timeout`: one deadline for all the calls it makes to the endpoint (a question asked a second time and the retry below included).
- **Busy endpoints:** an endpoint that answers `503` or `529` (overloaded) is asked once more, after the wait its `retry-after` asks for (1 second if none), when that leaves at least as long again before the request's deadline; otherwise, or if it fails again, the user gets an error to try later.
- **Access:** every signed-in user (Viewers and up, or their [access tokens](/operations/security#access-tokens)) can use the assistant once it is on; only Admins see or change its settings. API keys can't use it.

## API

See the [API reference](/reference/api#assistant).

```sh
curl http://localhost:5341/api/assistant/query \
  -H "Cookie: $SESSION" -H "X-TellTail-Csrf: 1" -H "Content-Type: application/json" \
  -d '{"question": "errors from checkout in the last hour, by service"}'
```
