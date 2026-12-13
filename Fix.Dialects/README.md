# StockSharp FIX dialects

Connect trading venues that use different FIX tags or conventions for the same order, execution report or market data subscription.

```shell
dotnet add package StockSharp.Fix.Dialects
```

## Adapt a venue dictionary

Compare a sample message from the venue with `DefaultFixDialect`. Check the security identifier, side, quantity and time fields first.

Use `BaseFixDialect` to implement the venue rules behind `IFixDialect`. Test with a logon, a market data refresh, an order acknowledgment and a fill. Verify that the decoded messages retain their instrument and transaction identifiers.

[API guide](https://doc.stocksharp.com/en/topics/api/connectors) · [Source](https://github.com/StockSharp/StockSharp/tree/master/Fix.Dialects) · [StockSharp.Fix.Core](https://www.nuget.org/packages/StockSharp.Fix.Core) · [StockSharp.Fix](https://www.nuget.org/packages/StockSharp.Fix)
