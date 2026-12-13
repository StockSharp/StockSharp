# StockSharp CSV market data import

Bring price history from a broker export into StockSharp storage. Map the columns once, check how the parser interprets a row and reuse that mapping for the rest of the files.

```shell
dotnet add package StockSharp.Algo.Import
```

## Import a trade file

1. Select the data type and define a `FieldMapping` for each input column. Check the instrument code, board, timestamp, price and volume.
2. Run `CsvParser.Parse` on a small stream. Inspect the first messages to catch reversed dates or decimal separators.
3. Give `CsvImporter` the security storage, exchange information and a storage lookup for each instrument. Its `Import` method returns the number of records and the last timestamp.

[Explore the storage examples](https://github.com/StockSharp/StockSharp/tree/master/Samples/03_Storage)

[API guide](https://doc.stocksharp.com/en/topics/api/import) · [Source](https://github.com/StockSharp/StockSharp/tree/master/Algo.Import) · [StockSharp.Algo.Export](https://www.nuget.org/packages/StockSharp.Algo.Export)
