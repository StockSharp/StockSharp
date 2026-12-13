# Dutch language pack for StockSharp

Display StockSharp trading terms, menu labels and messages in Dutch. Add this package to the application that uses StockSharp controls or the localization API.

```shell
dotnet add package StockSharp.Localization.nl
```

## Select Dutch

StockSharp looks for language packs next to `StockSharp.Localization.dll` at startup. Set the language before creating the first view.

```csharp
using StockSharp.Localization;

LocalizedStrings.ActiveLanguage = "nl";
System.Console.WriteLine(LocalizedStrings.GetString("Buy"));
```

| Resource key | Dutch |
| --- | --- |
| `Buy` | Kopen |
| `Sell` | Verkopen |
| `Price` | Prijs |

For a single label, use `LocalizedStrings.GetString("Price", "nl")` to leave the application language unchanged.

[All language packs](https://www.nuget.org/packages/StockSharp.Localization.all) · [Dutch resources](https://github.com/StockSharp/StockSharp/blob/master/Localization.Langs/nl/strings.json)
