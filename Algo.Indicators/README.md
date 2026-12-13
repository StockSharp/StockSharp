# StockSharp technical indicators

Calculate moving averages, oscillators and volatility measures as candles arrive. Use the same indicator on a live chart and in a historical strategy test.

```shell
dotnet add package StockSharp.Algo.Indicators
```

## Compare two moving averages

Create a separate indicator for each lookback period.

```csharp
using StockSharp.Algo.Indicators;

var fast = new SimpleMovingAverage { Length = 10 };
var slow = new SimpleMovingAverage { Length = 80 };
```

Feed both indicators the same sequence of candles. Wait until both report `IsFormed` before using a crossover as a signal. Keep separate instances for different instruments.

[Run the SMA example](https://github.com/StockSharp/StockSharp/tree/master/Samples/04_Indicators/01_SimpleSMA) · [Build a custom indicator](https://github.com/StockSharp/StockSharp/tree/master/Samples/04_Indicators/03_CreateOwn)

[API guide](https://doc.stocksharp.com/en/topics/api/indicators) · [Source](https://github.com/StockSharp/StockSharp/tree/master/Algo.Indicators) · [StockSharp.Algo.Strategies](https://www.nuget.org/packages/StockSharp.Algo.Strategies)
