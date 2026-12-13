# Thai language pack for StockSharp

Display StockSharp trading terms, menu labels and messages in Thai. Add this package to the application that uses StockSharp controls or the localization API.

```shell
dotnet add package StockSharp.Localization.th
```

## Select Thai

StockSharp looks for language packs next to `StockSharp.Localization.dll` at startup. Set the language before creating the first view.

```csharp
using StockSharp.Localization;

LocalizedStrings.ActiveLanguage = "th";
System.Console.WriteLine(LocalizedStrings.GetString("Buy"));
```

| Resource key | Thai |
| --- | --- |
| `Buy` | ซื้อ |
| `Sell` | ขาย |
| `Price` | ราคา |

For a single label, use `LocalizedStrings.GetString("Price", "th")` to leave the application language unchanged.

[All language packs](https://www.nuget.org/packages/StockSharp.Localization.all) · [Thai resources](https://github.com/StockSharp/StockSharp/blob/master/Localization.Langs/th/strings.json)
