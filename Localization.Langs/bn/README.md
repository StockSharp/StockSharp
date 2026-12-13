# Bengali language pack for StockSharp

Display StockSharp trading terms, menu labels and messages in Bengali. Add this package to the application that uses StockSharp controls or the localization API.

```shell
dotnet add package StockSharp.Localization.bn
```

## Select Bengali

StockSharp looks for language packs next to `StockSharp.Localization.dll` at startup. Set the language before creating the first view.

```csharp
using StockSharp.Localization;

LocalizedStrings.ActiveLanguage = "bn";
System.Console.WriteLine(LocalizedStrings.GetString("Buy"));
```

| Resource key | Bengali |
| --- | --- |
| `Buy` | কিনুন |
| `Sell` | বিক্রি করুন |
| `Price` | দাম |

For a single label, use `LocalizedStrings.GetString("Price", "bn")` to leave the application language unchanged.

[All language packs](https://www.nuget.org/packages/StockSharp.Localization.all) · [Bengali resources](https://github.com/StockSharp/StockSharp/blob/master/Localization.Langs/bn/strings.json)
