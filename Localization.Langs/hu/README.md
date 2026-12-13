# Hungarian language pack for StockSharp

Display StockSharp trading terms, menu labels and messages in Hungarian. Add this package to the application that uses StockSharp controls or the localization API.

```shell
dotnet add package StockSharp.Localization.hu
```

## Select Hungarian

StockSharp looks for language packs next to `StockSharp.Localization.dll` at startup. Set the language before creating the first view.

```csharp
using StockSharp.Localization;

LocalizedStrings.ActiveLanguage = "hu";
System.Console.WriteLine(LocalizedStrings.GetString("Buy"));
```

| Resource key | Hungarian |
| --- | --- |
| `Buy` | Vásárol |
| `Sell` | Eladni |
| `Price` | Ár |

For a single label, use `LocalizedStrings.GetString("Price", "hu")` to leave the application language unchanged.

[All language packs](https://www.nuget.org/packages/StockSharp.Localization.all) · [Hungarian resources](https://github.com/StockSharp/StockSharp/blob/master/Localization.Langs/hu/strings.json)
