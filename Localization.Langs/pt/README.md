# Portuguese language pack for StockSharp

Display StockSharp trading terms, menu labels and messages in Portuguese. Add this package to the application that uses StockSharp controls or the localization API.

```shell
dotnet add package StockSharp.Localization.pt
```

## Select Portuguese

StockSharp looks for language packs next to `StockSharp.Localization.dll` at startup. Set the language before creating the first view.

```csharp
using StockSharp.Localization;

LocalizedStrings.ActiveLanguage = "pt";
System.Console.WriteLine(LocalizedStrings.GetString("Buy"));
```

| Resource key | Portuguese |
| --- | --- |
| `Buy` | Comprar |
| `Sell` | Vender |
| `Price` | Preço |

For a single label, use `LocalizedStrings.GetString("Price", "pt")` to leave the application language unchanged.

[All language packs](https://www.nuget.org/packages/StockSharp.Localization.all) · [Portuguese resources](https://github.com/StockSharp/StockSharp/blob/master/Localization.Langs/pt/strings.json)
