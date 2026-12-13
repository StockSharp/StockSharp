# Finnish language pack for StockSharp

Display StockSharp trading terms, menu labels and messages in Finnish. Add this package to the application that uses StockSharp controls or the localization API.

```shell
dotnet add package StockSharp.Localization.fi
```

## Select Finnish

StockSharp looks for language packs next to `StockSharp.Localization.dll` at startup. Set the language before creating the first view.

```csharp
using StockSharp.Localization;

LocalizedStrings.ActiveLanguage = "fi";
System.Console.WriteLine(LocalizedStrings.GetString("Buy"));
```

| Resource key | Finnish |
| --- | --- |
| `Buy` | Osta |
| `Sell` | Myy |
| `Price` | Hinta |

For a single label, use `LocalizedStrings.GetString("Price", "fi")` to leave the application language unchanged.

[All language packs](https://www.nuget.org/packages/StockSharp.Localization.all) · [Finnish resources](https://github.com/StockSharp/StockSharp/blob/master/Localization.Langs/fi/strings.json)
