# Uzbek language pack for StockSharp

Display StockSharp trading terms, menu labels and messages in Uzbek. Add this package to the application that uses StockSharp controls or the localization API.

```shell
dotnet add package StockSharp.Localization.uz
```

## Select Uzbek

StockSharp looks for language packs next to `StockSharp.Localization.dll` at startup. Set the language before creating the first view.

```csharp
using StockSharp.Localization;

LocalizedStrings.ActiveLanguage = "uz";
System.Console.WriteLine(LocalizedStrings.GetString("Buy"));
```

| Resource key | Uzbek |
| --- | --- |
| `Buy` | Sotib olish |
| `Sell` | Sotish |
| `Price` | Narx |

For a single label, use `LocalizedStrings.GetString("Price", "uz")` to leave the application language unchanged.

[All language packs](https://www.nuget.org/packages/StockSharp.Localization.all) · [Uzbek resources](https://github.com/StockSharp/StockSharp/blob/master/Localization.Langs/uz/strings.json)
