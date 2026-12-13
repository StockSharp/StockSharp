# Norwegian language pack for StockSharp

Display StockSharp trading terms, menu labels and messages in Norwegian. Add this package to the application that uses StockSharp controls or the localization API.

```shell
dotnet add package StockSharp.Localization.no
```

## Select Norwegian

StockSharp looks for language packs next to `StockSharp.Localization.dll` at startup. Set the language before creating the first view.

```csharp
using StockSharp.Localization;

LocalizedStrings.ActiveLanguage = "no";
System.Console.WriteLine(LocalizedStrings.GetString("Buy"));
```

| Resource key | Norwegian |
| --- | --- |
| `Buy` | Kjøp |
| `Sell` | Selge |
| `Price` | Pris |

For a single label, use `LocalizedStrings.GetString("Price", "no")` to leave the application language unchanged.

[All language packs](https://www.nuget.org/packages/StockSharp.Localization.all) · [Norwegian resources](https://github.com/StockSharp/StockSharp/blob/master/Localization.Langs/no/strings.json)
