# German language pack for StockSharp

Display StockSharp trading terms, menu labels and messages in German. Add this package to the application that uses StockSharp controls or the localization API.

```shell
dotnet add package StockSharp.Localization.de
```

## Select German

StockSharp looks for language packs next to `StockSharp.Localization.dll` at startup. Set the language before creating the first view.

```csharp
using StockSharp.Localization;

LocalizedStrings.ActiveLanguage = "de";
System.Console.WriteLine(LocalizedStrings.GetString("Buy"));
```

| Resource key | German |
| --- | --- |
| `Buy` | Kaufen |
| `Sell` | Verkaufen |
| `Price` | Preis |

For a single label, use `LocalizedStrings.GetString("Price", "de")` to leave the application language unchanged.

[All language packs](https://www.nuget.org/packages/StockSharp.Localization.all) · [German resources](https://github.com/StockSharp/StockSharp/blob/master/Localization.Langs/de/strings.json)
