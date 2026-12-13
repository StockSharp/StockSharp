# StockSharp strategy development

Build a trading strategy in C# and use it in a backtest or with a broker connection. The strategy owns the trading rules, subscriptions, orders and position tracking.

```shell
dotnet add package StockSharp.Algo.Strategies
```

## From market data to a signal

1. Derive your class from `Strategy`. Expose the values you want to vary, such as a candle interval and a lookback period, as strategy parameters.
2. Subscribe to the instrument and update your indicators when a candle closes.
3. Check the current position and outstanding orders before placing an order. Run the same strategy on historical data and inspect its trades.

[Browse working strategy projects](https://github.com/StockSharp/StockSharp/tree/master/Samples/06_Strategies)

[API guide](https://doc.stocksharp.com/en/topics/api/strategies) · [Source](https://github.com/StockSharp/StockSharp/tree/master/Algo.Strategies) · [StockSharp.Algo.Indicators](https://www.nuget.org/packages/StockSharp.Algo.Indicators) · [StockSharp.Algo.Testing](https://www.nuget.org/packages/StockSharp.Algo.Testing)
