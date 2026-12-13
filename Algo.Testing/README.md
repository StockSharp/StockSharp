# StockSharp backtesting and market simulation

Replay historical events through a strategy and observe the resulting orders, fills and portfolio changes. Vary execution assumptions separately from strategy parameters.

```shell
dotnet add package StockSharp.Algo.Testing
```

## Set up a repeatable test

Create a `HistoryEmulationConnector` with a security provider, a portfolio provider and your storage registry. Set the test dates, choose the starting portfolio and attach the strategy to the connector.

Run the same period twice with different commission settings. Compare the trade list as well as the final portfolio value to see where the difference came from.

[Console backtest](https://github.com/StockSharp/StockSharp/tree/master/Samples/07_Testing/04_HistoryConsole) · [Optimization sample](https://github.com/StockSharp/StockSharp/tree/master/Samples/07_Testing/02_Optimization)

[API guide](https://doc.stocksharp.com/en/topics/api/testing) · [Source](https://github.com/StockSharp/StockSharp/tree/master/Algo.Testing) · [StockSharp.MatchingEngine](https://www.nuget.org/packages/StockSharp.MatchingEngine) · [StockSharp.Reporting](https://www.nuget.org/packages/StockSharp.Reporting)
