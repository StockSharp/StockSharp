# Chinese language pack for StockSharp

Display StockSharp trading terms, menu labels and messages in Chinese. Add this package to the application that uses StockSharp controls or the localization API.

```shell
dotnet add package StockSharp.Localization.zh
```

## Select Chinese

StockSharp looks for language packs next to `StockSharp.Localization.dll` at startup. Set the language before creating the first view.

```csharp
using StockSharp.Localization;

LocalizedStrings.ActiveLanguage = "zh";
System.Console.WriteLine(LocalizedStrings.GetString("Buy"));
```

| Resource key | Chinese |
| --- | --- |
| `Buy` | 买 |
| `Sell` | 卖出 |
| `Price` | 价格 |

For a single label, use `LocalizedStrings.GetString("Price", "zh")` to leave the application language unchanged.

[All language packs](https://www.nuget.org/packages/StockSharp.Localization.all) · [Chinese resources](https://github.com/StockSharp/StockSharp/blob/master/Localization.Langs/zh/strings.json)
