# Catalan language pack for StockSharp

Display StockSharp trading terms, menu labels and messages in Catalan. Add this package to the application that uses StockSharp controls or the localization API.

```shell
dotnet add package StockSharp.Localization.ca
```

## Select Catalan

StockSharp looks for language packs next to `StockSharp.Localization.dll` at startup. Set the language before creating the first view.

```csharp
using StockSharp.Localization;

LocalizedStrings.ActiveLanguage = "ca";
System.Console.WriteLine(LocalizedStrings.GetString("Buy"));
```

| Resource key | Catalan |
| --- | --- |
| `Buy` | Comprar |
| `Sell` | Vendre |
| `Price` | Preu |

For a single label, use `LocalizedStrings.GetString("Price", "ca")` to leave the application language unchanged.

[All language packs](https://www.nuget.org/packages/StockSharp.Localization.all) · [Catalan resources](https://github.com/StockSharp/StockSharp/blob/master/Localization.Langs/ca/strings.json)
