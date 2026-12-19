# Aquarium Store — ASL demo scenarios

Day-to-day business scenarios for an aquarium store, each one a complete StepFlow state
machine exercising a different slice of the DSL. Run them through the builder UI, the REST API,
or the test suite (`StepFunctionsApp.Tests/AquariumDemoTests.cs` runs every flow end-to-end
against an in-memory broker).

| Flow | Scenario | ASL features exercised |
|:-----|:---------|:-----------------------|
| `aq-goods-receipt.json` | Supplier delivery arrives on `goods-received`; damaged batches are quarantined and claimed, clean stock is booked | `queue://` receive with `waitSeconds` + Retry, Choice (`IsPresent`), `eav://` write, `queue://` send, ResultPath chaining |
| `aq-order-processing.json` | Customer order: credit rule, shipping form, approval above $5000, parallel fulfilment | `rule://` (SQL rule), Choice, **FormCapture**, **HumanTask**, Parallel, `eav://`, `queue://` |
| `aq-supplier-invoice.json` | Supplier invoice: line totals via DuckDB, AP approval above $1000, archive + notify | `transform://query` (inline DuckDB data), Choice, HumanTask, `eav://`, `queue://` |
| `aq-tank-project.json` | Custom tank build: BOM costing, budget guard, supplier lead time, missing-confirmation chase | `transform://query`, Choice → **Fail** (custom error), Wait, **Catch** (`States.ALL`), `queue://` send/receive |
| `aq-duplicate-guard.json` | Redelivered order message must not be processed twice | Receive-side **duplicate detection** (`Messaging.DuplicateMessage`) caught by Catch, `internal://echo` |

## Queues used

`goods-received`, `orders`, `orders-rejected`, `inventory-updates`, `supplier-exceptions`,
`fulfilment`, `accounts-payable`, `supplier-orders`, `supplier-confirmations`.

The engine declares queues on first use (durable + quorum when
`Messaging:RabbitMq:UseQuorumQueues` is on — the default).

## Forms

`aq-order-processing.json` captures via form `shipping-details` — create it in the UI (or via
`POST /api/forms`) with at least one field; the demo test saves it programmatically.

## Rules

`aq-order-processing.json` calls `rule://CreditCheck` — register the rule with:

```json
{
  "ruleId": "CreditCheck",
  "name": "Order credit check",
  "expression": "SELECT CASE WHEN {creditScore} >= 600 THEN 1 ELSE 0 END"
}
```

## Running against the live broker

Point `appsettings.json` at the broker (defaults: RabbitMQ `192.168.10.31`, user `stepflow`),
register the flow JSONs (`POST /api/flows` or the UI), publish a message to `orders`:

```json
{ "orderId": "AQ-100", "creditScore": 700, "total": 8000, "sku": "FISH-1" }
```

…then complete the suspended human task (`GET /api/human-tasks`, `POST /api/human-tasks/{id}/complete`)
and submit the shipping form when prompted.

## Notes

- `aq-supplier-invoice.json` starts from a *parsed* invoice payload. In production the external
  file itself (CSV/XML/JSON drop) is staged and parsed by a DataExchange profile
  (`dataexchange://<profileId>`), whose output feeds this flow — the file-monitor trigger can
  start the flow directly (`DataExchangeProfile.FlowId`).
- Demo waits are short (1s) to keep tests fast; production lead times belong in `SecondsPath`
  or a scheduled resume.
