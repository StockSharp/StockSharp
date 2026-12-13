# StockSharp order matching engine

Simulate how incoming orders interact with an order book. Use the engine for paper trading, historical simulation and automated tests of order handling.

```shell
dotnet add package StockSharp.MatchingEngine
```

## Test a partial fill

Set up a `MatchingEngineAdapter` with the instrument and a simulated portfolio. Provide a book with a small quantity at the best offer, then submit a larger limit buy at that price.

Inspect the execution messages, remaining order volume and portfolio changes. Cancel the remainder to check how the strategy handles a partially executed order.

For a complete strategy run, start with the [backtesting samples](https://github.com/StockSharp/StockSharp/tree/master/Samples/07_Testing).

[API guide](https://doc.stocksharp.com/en/topics/api/testing) · [Source](https://github.com/StockSharp/StockSharp/tree/master/MatchingEngine) · [StockSharp.Algo.Testing](https://www.nuget.org/packages/StockSharp.Algo.Testing)
