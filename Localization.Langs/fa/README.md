# Persian language pack for StockSharp

Display StockSharp trading terms, menu labels and messages in Persian. Add this package to the application that uses StockSharp controls or the localization API.

```shell
dotnet add package StockSharp.Localization.fa
```

## Select Persian

StockSharp looks for language packs next to `StockSharp.Localization.dll` at startup. Set the language before creating the first view.

```csharp
using StockSharp.Localization;

LocalizedStrings.ActiveLanguage = "fa";
System.Console.WriteLine(LocalizedStrings.GetString("Buy"));
```

| Resource key | Persian |
| --- | --- |
| `Buy` | خرید |
| `Sell` | فروختن |
| `Price` | قیمت |

For a single label, use `LocalizedStrings.GetString("Price", "fa")` to leave the application language unchanged.

[All language packs](https://www.nuget.org/packages/StockSharp.Localization.all) · [Persian resources](https://github.com/StockSharp/StockSharp/blob/master/Localization.Langs/fa/strings.json)
