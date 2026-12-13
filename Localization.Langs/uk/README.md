# Ukrainian language pack for StockSharp

Display StockSharp trading terms, menu labels and messages in Ukrainian. Add this package to the application that uses StockSharp controls or the localization API.

```shell
dotnet add package StockSharp.Localization.uk
```

## Select Ukrainian

StockSharp looks for language packs next to `StockSharp.Localization.dll` at startup. Set the language before creating the first view.

```csharp
using StockSharp.Localization;

LocalizedStrings.ActiveLanguage = "uk";
System.Console.WriteLine(LocalizedStrings.GetString("Buy"));
```

| Resource key | Ukrainian |
| --- | --- |
| `Buy` | Купити |
| `Sell` | Продати |
| `Price` | Ціна |

For a single label, use `LocalizedStrings.GetString("Price", "uk")` to leave the application language unchanged.

[All language packs](https://www.nuget.org/packages/StockSharp.Localization.all) · [Ukrainian resources](https://github.com/StockSharp/StockSharp/blob/master/Localization.Langs/uk/strings.json)
