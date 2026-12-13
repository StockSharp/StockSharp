# French language pack for StockSharp

Display StockSharp trading terms, menu labels and messages in French. Add this package to the application that uses StockSharp controls or the localization API.

```shell
dotnet add package StockSharp.Localization.fr
```

## Select French

StockSharp looks for language packs next to `StockSharp.Localization.dll` at startup. Set the language before creating the first view.

```csharp
using StockSharp.Localization;

LocalizedStrings.ActiveLanguage = "fr";
System.Console.WriteLine(LocalizedStrings.GetString("Buy"));
```

| Resource key | French |
| --- | --- |
| `Buy` | Acheter |
| `Sell` | Vendre |
| `Price` | Prix |

For a single label, use `LocalizedStrings.GetString("Price", "fr")` to leave the application language unchanged.

[All language packs](https://www.nuget.org/packages/StockSharp.Localization.all) · [French resources](https://github.com/StockSharp/StockSharp/blob/master/Localization.Langs/fr/strings.json)
