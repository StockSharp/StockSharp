# Vietnamese language pack for StockSharp

Display StockSharp trading terms, menu labels and messages in Vietnamese. Add this package to the application that uses StockSharp controls or the localization API.

```shell
dotnet add package StockSharp.Localization.vi
```

## Select Vietnamese

StockSharp looks for language packs next to `StockSharp.Localization.dll` at startup. Set the language before creating the first view.

```csharp
using StockSharp.Localization;

LocalizedStrings.ActiveLanguage = "vi";
System.Console.WriteLine(LocalizedStrings.GetString("Buy"));
```

| Resource key | Vietnamese |
| --- | --- |
| `Buy` | Mua |
| `Sell` | Bán |
| `Price` | Giá |

For a single label, use `LocalizedStrings.GetString("Price", "vi")` to leave the application language unchanged.

[All language packs](https://www.nuget.org/packages/StockSharp.Localization.all) · [Vietnamese resources](https://github.com/StockSharp/StockSharp/blob/master/Localization.Langs/vi/strings.json)
