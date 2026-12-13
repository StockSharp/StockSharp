# Arabic language pack for StockSharp

Display StockSharp trading terms, menu labels and messages in Arabic. Add this package to the application that uses StockSharp controls or the localization API.

```shell
dotnet add package StockSharp.Localization.ar
```

## Select Arabic

StockSharp looks for language packs next to `StockSharp.Localization.dll` at startup. Set the language before creating the first view.

```csharp
using StockSharp.Localization;

LocalizedStrings.ActiveLanguage = "ar";
System.Console.WriteLine(LocalizedStrings.GetString("Buy"));
```

| Resource key | Arabic |
| --- | --- |
| `Buy` | شراء |
| `Sell` | بيع |
| `Price` | السعر |

For a single label, use `LocalizedStrings.GetString("Price", "ar")` to leave the application language unchanged.

[All language packs](https://www.nuget.org/packages/StockSharp.Localization.all) · [Arabic resources](https://github.com/StockSharp/StockSharp/blob/master/Localization.Langs/ar/strings.json)
