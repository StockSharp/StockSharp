# Polish language pack for StockSharp

Display StockSharp trading terms, menu labels and messages in Polish. Add this package to the application that uses StockSharp controls or the localization API.

```shell
dotnet add package StockSharp.Localization.pl
```

## Select Polish

StockSharp looks for language packs next to `StockSharp.Localization.dll` at startup. Set the language before creating the first view.

```csharp
using StockSharp.Localization;

LocalizedStrings.ActiveLanguage = "pl";
System.Console.WriteLine(LocalizedStrings.GetString("Buy"));
```

| Resource key | Polish |
| --- | --- |
| `Buy` | Kup |
| `Sell` | Sprzedaj |
| `Price` | Cena |

For a single label, use `LocalizedStrings.GetString("Price", "pl")` to leave the application language unchanged.

[All language packs](https://www.nuget.org/packages/StockSharp.Localization.all) · [Polish resources](https://github.com/StockSharp/StockSharp/blob/master/Localization.Langs/pl/strings.json)
