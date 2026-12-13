# Danish language pack for StockSharp

Display StockSharp trading terms, menu labels and messages in Danish. Add this package to the application that uses StockSharp controls or the localization API.

```shell
dotnet add package StockSharp.Localization.da
```

## Select Danish

StockSharp looks for language packs next to `StockSharp.Localization.dll` at startup. Set the language before creating the first view.

```csharp
using StockSharp.Localization;

LocalizedStrings.ActiveLanguage = "da";
System.Console.WriteLine(LocalizedStrings.GetString("Buy"));
```

| Resource key | Danish |
| --- | --- |
| `Buy` | Køb |
| `Sell` | Sælge |
| `Price` | Pris |

For a single label, use `LocalizedStrings.GetString("Price", "da")` to leave the application language unchanged.

[All language packs](https://www.nuget.org/packages/StockSharp.Localization.all) · [Danish resources](https://github.com/StockSharp/StockSharp/blob/master/Localization.Langs/da/strings.json)
