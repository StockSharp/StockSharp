# StockSharp strategy reports

Turn the results of a trading strategy into a CSV file for analysis or an Excel workbook for review. Both formats use the same report source.

```shell
dotnet add package StockSharp.Reporting
```

## Write a report to a stream

Select `CsvReportGenerator` or `ExcelReportGenerator` through `IReportGenerator`. Supply an `IReportSource` for the completed run and an output stream.

```csharp
await generator.Generate(source, outputStream, cancellationToken);
```

Keep each file together with the parameters and test interval. Use CSV for automated comparisons and Excel when you want to examine a run in a spreadsheet.

[API guide](https://doc.stocksharp.com/en/topics/api/testing) · [Source](https://github.com/StockSharp/StockSharp/tree/master/Reporting) · [StockSharp.Algo.Strategies](https://www.nuget.org/packages/StockSharp.Algo.Strategies) · [StockSharp.Algo.Testing](https://www.nuget.org/packages/StockSharp.Algo.Testing)
