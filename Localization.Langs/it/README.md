# Italian language pack for StockSharp

Display StockSharp trading terms, menu labels and messages in Italian. Add this package to the application that uses StockSharp controls or the localization API.

```shell
dotnet add package StockSharp.Localization.it
```

## Select Italian

StockSharp looks for language packs next to `StockSharp.Localization.dll` at startup. Set the language before creating the first view.

```csharp
using StockSharp.Localization;

LocalizedStrings.ActiveLanguage = "it";
System.Console.WriteLine(LocalizedStrings.GetString("Buy"));
```

| Resource key | Italian |
| --- | --- |
| `Buy` | Acquista |
| `Sell` | Vendi |
| `Price` | Prezzo |

For a single label, use `LocalizedStrings.GetString("Price", "it")` to leave the application language unchanged.

[All language packs](https://www.nuget.org/packages/StockSharp.Localization.all) · [Italian resources](https://github.com/StockSharp/StockSharp/blob/master/Localization.Langs/it/strings.json)
