# Russian language pack for StockSharp

Display StockSharp trading terms, menu labels and messages in Russian. Add this package to the application that uses StockSharp controls or the localization API.

```shell
dotnet add package StockSharp.Localization.ru
```

## Select Russian

StockSharp looks for language packs next to `StockSharp.Localization.dll` at startup. Set the language before creating the first view.

```csharp
using StockSharp.Localization;

LocalizedStrings.ActiveLanguage = "ru";
System.Console.WriteLine(LocalizedStrings.GetString("Buy"));
```

| Resource key | Russian |
| --- | --- |
| `Buy` | Купить |
| `Sell` | Продать |
| `Price` | Цена |

For a single label, use `LocalizedStrings.GetString("Price", "ru")` to leave the application language unchanged.

[All language packs](https://www.nuget.org/packages/StockSharp.Localization.all) · [Russian resources](https://github.com/StockSharp/StockSharp/blob/master/Localization.Langs/ru/strings.json)
