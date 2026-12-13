# Slovak language pack for StockSharp

Display StockSharp trading terms, menu labels and messages in Slovak. Add this package to the application that uses StockSharp controls or the localization API.

```shell
dotnet add package StockSharp.Localization.sk
```

## Select Slovak

StockSharp looks for language packs next to `StockSharp.Localization.dll` at startup. Set the language before creating the first view.

```csharp
using StockSharp.Localization;

LocalizedStrings.ActiveLanguage = "sk";
System.Console.WriteLine(LocalizedStrings.GetString("Buy"));
```

| Resource key | Slovak |
| --- | --- |
| `Buy` | Kúpiť |
| `Sell` | Predať |
| `Price` | Cena |

For a single label, use `LocalizedStrings.GetString("Price", "sk")` to leave the application language unchanged.

[All language packs](https://www.nuget.org/packages/StockSharp.Localization.all) · [Slovak resources](https://github.com/StockSharp/StockSharp/blob/master/Localization.Langs/sk/strings.json)
