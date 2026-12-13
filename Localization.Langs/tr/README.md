# Turkish language pack for StockSharp

Display StockSharp trading terms, menu labels and messages in Turkish. Add this package to the application that uses StockSharp controls or the localization API.

```shell
dotnet add package StockSharp.Localization.tr
```

## Select Turkish

StockSharp looks for language packs next to `StockSharp.Localization.dll` at startup. Set the language before creating the first view.

```csharp
using StockSharp.Localization;

LocalizedStrings.ActiveLanguage = "tr";
System.Console.WriteLine(LocalizedStrings.GetString("Buy"));
```

| Resource key | Turkish |
| --- | --- |
| `Buy` | Satın Al |
| `Sell` | Sat |
| `Price` | Fiyat |

For a single label, use `LocalizedStrings.GetString("Price", "tr")` to leave the application language unchanged.

[All language packs](https://www.nuget.org/packages/StockSharp.Localization.all) · [Turkish resources](https://github.com/StockSharp/StockSharp/blob/master/Localization.Langs/tr/strings.json)
