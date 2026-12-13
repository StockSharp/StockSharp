# Spanish language pack for StockSharp

Display StockSharp trading terms, menu labels and messages in Spanish. Add this package to the application that uses StockSharp controls or the localization API.

```shell
dotnet add package StockSharp.Localization.es
```

## Select Spanish

StockSharp looks for language packs next to `StockSharp.Localization.dll` at startup. Set the language before creating the first view.

```csharp
using StockSharp.Localization;

LocalizedStrings.ActiveLanguage = "es";
System.Console.WriteLine(LocalizedStrings.GetString("Buy"));
```

| Resource key | Spanish |
| --- | --- |
| `Buy` | Comprar |
| `Sell` | Vender |
| `Price` | Precio |

For a single label, use `LocalizedStrings.GetString("Price", "es")` to leave the application language unchanged.

[All language packs](https://www.nuget.org/packages/StockSharp.Localization.all) · [Spanish resources](https://github.com/StockSharp/StockSharp/blob/master/Localization.Langs/es/strings.json)
