# Logging library setups

The easiest way to send logs from an application is OpenTelemetry: every major language has an SDK and a bridge from its usual logging library, and all of them are configured with the same environment variables. Each example below logs `Order 42 shipped` with an `OrderId` property; each was run against a TellTail server and the event checked.

## Common settings

```sh
export OTEL_EXPORTER_OTLP_ENDPOINT=http://localhost:5341        # SDKs append /v1/logs
export OTEL_EXPORTER_OTLP_HEADERS="Authorization=Bearer%20$TELLTAIL_KEY"
export OTEL_SERVICE_NAME=shop                                   # becomes @Service
```

Keep the `%20`: header values in this variable are URL-encoded, and every SDK below decodes it. For gRPC, point the endpoint at port `4317` instead and use the SDK's gRPC exporter (see [OTLP](/ingest/otlp#otlp-grpc)). Without a key the server answers `401`.

Batching exporters send in the background: flush or shut the provider down before the process exits, as the examples do.

## .NET: ILogger

```sh
dotnet add package OpenTelemetry.Exporter.OpenTelemetryProtocol --version 1.21.0
```

```csharp
using Microsoft.Extensions.Logging;
using OpenTelemetry.Logs;

// Endpoint, protocol, headers and service name come from the OTEL_* variables.
using var loggerFactory = LoggerFactory.Create(builder =>
    builder.AddOpenTelemetry(otel => otel.AddOtlpExporter()));

var logger = loggerFactory.CreateLogger("Shop");
logger.LogInformation("Order {OrderId} shipped", 42);
// Disposing the factory flushes pending logs.
```

The .NET exporter speaks gRPC by default: also set `OTEL_EXPORTER_OTLP_PROTOCOL=http/protobuf` for port 5341, or point the endpoint at port 4317. In ASP.NET Core, call `builder.Logging.AddOpenTelemetry(otel => otel.AddOtlpExporter())` instead.

TellTail keeps the message template: the event's `@MessageTemplate` is `Order {OrderId} shipped`, `@Message` is `Order 42 shipped` and `OrderId` is the number `42`.

## .NET: Serilog

```sh
dotnet add package Serilog --version 4.4.1
dotnet add package Serilog.Sinks.OpenTelemetry --version 4.3.0
```

```csharp
using Serilog;

// Endpoint, protocol, headers and service name come from the OTEL_* variables.
Log.Logger = new LoggerConfiguration()
    .WriteTo.OpenTelemetry()
    .CreateLogger();

Log.Information("Order {OrderId} shipped", 42);

Log.CloseAndFlush();
```

Like the .NET exporter, the sink defaults to gRPC: set `OTEL_EXPORTER_OTLP_PROTOCOL=http/protobuf` for port 5341. Serilog sends the template in a `message_template.text` attribute; TellTail uses it as the event's `@MessageTemplate` and keeps the rendered text as `@Message`.

## Node.js

```sh
npm install --save-exact @opentelemetry/api@1.10.0 @opentelemetry/sdk-logs@3.1.2 \
  @opentelemetry/exporter-logs-otlp-http@0.302.0 @opentelemetry/resources@3.1.2
```

```js
import { logs, SeverityNumber } from '@opentelemetry/api';
import { LoggerProvider, BatchLogRecordProcessor } from '@opentelemetry/sdk-logs';
import { OTLPLogExporter } from '@opentelemetry/exporter-logs-otlp-http';
import { resourceFromAttributes } from '@opentelemetry/resources';

// Endpoint and headers come from the OTEL_EXPORTER_OTLP_* variables.
const provider = new LoggerProvider({
  resource: resourceFromAttributes({ 'service.name': 'shop' }),
  processors: [new BatchLogRecordProcessor({ exporter: new OTLPLogExporter() })],
});
logs.setGlobalLoggerProvider(provider);

const logger = logs.getLogger('shop');
logger.emit({
  severityNumber: SeverityNumber.INFO,
  severityText: 'INFO',
  body: 'Order 42 shipped',
  attributes: { OrderId: 42 },
});

await provider.shutdown();
```

A bare `LoggerProvider` doesn't read `OTEL_SERVICE_NAME`, so the service name is set in code.

### winston

Add `winston@3.19.0` and `@opentelemetry/winston-transport@0.35.0`, create the provider as above, then:

```js
import { OpenTelemetryTransportV3 } from '@opentelemetry/winston-transport';
import winston from 'winston';

const logger = winston.createLogger({
  level: 'info',
  transports: [new winston.transports.Console(), new OpenTelemetryTransportV3()],
});

logger.info('Order 42 shipped', { OrderId: 42 });
await provider.shutdown();
```

## Python

```sh
pip install opentelemetry-sdk==1.45.3 opentelemetry-exporter-otlp-proto-http==1.45.3 \
  opentelemetry-instrumentation-logging==0.66b3
```

```python
import logging

from opentelemetry._logs import set_logger_provider
from opentelemetry.exporter.otlp.proto.http._log_exporter import OTLPLogExporter
from opentelemetry.instrumentation.logging.handler import LoggingHandler
from opentelemetry.sdk._logs import LoggerProvider
from opentelemetry.sdk._logs.export import BatchLogRecordProcessor

# Endpoint, headers and service name come from the OTEL_* variables.
provider = LoggerProvider()
provider.add_log_record_processor(BatchLogRecordProcessor(OTLPLogExporter()))
set_logger_provider(provider)

root = logging.getLogger()
root.setLevel(logging.INFO)
root.addHandler(LoggingHandler(logger_provider=provider))

log = logging.getLogger("shop")
log.info("Order %s shipped", 42, extra={"OrderId": 42})

provider.shutdown()
```

Properties go in `extra`. Add the handler with `addHandler`, not `logging.basicConfig(handlers=[...])`: `basicConfig` gives it a formatter and the message arrives as `INFO:shop:Order 42 shipped`. For gRPC, install `opentelemetry-exporter-otlp-proto-grpc==1.45.3` and import `OTLPLogExporter` from `opentelemetry.exporter.otlp.proto.grpc._log_exporter`.

## Go

```sh
go get go.opentelemetry.io/contrib/bridges/otelslog@v0.21.0 \
       go.opentelemetry.io/otel/exporters/otlp/otlplog/otlploghttp@v0.23.0 \
       go.opentelemetry.io/otel/sdk/log@v1.47.0
```

```go
package main

import (
	"context"
	"log/slog"

	"go.opentelemetry.io/contrib/bridges/otelslog"
	"go.opentelemetry.io/otel/exporters/otlp/otlplog/otlploghttp"
	sdklog "go.opentelemetry.io/otel/sdk/log"
)

func main() {
	ctx := context.Background()

	// Endpoint, headers and service name come from the OTEL_* variables.
	exporter, err := otlploghttp.New(ctx)
	if err != nil {
		panic(err)
	}
	provider := sdklog.NewLoggerProvider(sdklog.WithProcessor(sdklog.NewBatchProcessor(exporter)))
	defer provider.Shutdown(ctx)

	logger := slog.New(otelslog.NewHandler("shop", otelslog.WithLoggerProvider(provider)))
	logger.Info("Order 42 shipped", "OrderId", 42)
}
```

## Java

The OpenTelemetry Java agent captures java.util.logging, Logback and Log4j without code changes:

```sh
curl -L -o opentelemetry-javaagent.jar \
  https://github.com/open-telemetry/opentelemetry-java-instrumentation/releases/download/v2.34.0/opentelemetry-javaagent.jar

export OTEL_SERVICE_NAME=shop
export OTEL_EXPORTER_OTLP_ENDPOINT=http://localhost:5341
export OTEL_EXPORTER_OTLP_HEADERS="Authorization=Bearer%20$TELLTAIL_KEY"
java -javaagent:opentelemetry-javaagent.jar -jar app.jar
```

The agent uses `http/protobuf` by default and also sends traces (set `OTEL_TRACES_EXPORTER=none` and `OTEL_METRICS_EXPORTER=none` for logs only; TellTail doesn't accept metrics). It flushes when the JVM exits. It won't start for single-file source launches (`java Main.java`); compile first.

With SLF4J 2 and Logback, structured properties need `OTEL_INSTRUMENTATION_LOGBACK_APPENDER_EXPERIMENTAL_CAPTURE_KEY_VALUE_PAIR_ATTRIBUTES=true`:

```java
log.atInfo().addKeyValue("OrderId", 42).log("Order 42 shipped");
```

## Without OpenTelemetry

Anything that can write CLEF lines or JSON can post to [`/ingest/clef` or `/api/ingest/json`](/ingest/http) with the same API key. CLEF clients that send the compat API key header work unchanged.
