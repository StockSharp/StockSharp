# Tamil language pack for StockSharp

Display StockSharp trading terms, menu labels and messages in Tamil. Add this package to the application that uses StockSharp controls or the localization API.

```shell
dotnet add package StockSharp.Localization.ta
```

## Select Tamil

StockSharp looks for language packs next to `StockSharp.Localization.dll` at startup. Set the language before creating the first view.

```csharp
using StockSharp.Localization;

LocalizedStrings.ActiveLanguage = "ta";
System.Console.WriteLine(LocalizedStrings.GetString("Buy"));
```

| Resource key | Tamil |
| --- | --- |
| `Buy` | வாங்கு |
| `Sell` | விற்கவும் |
| `Price` | விலை |

For a single label, use `LocalizedStrings.GetString("Price", "ta")` to leave the application language unchanged.

[All language packs](https://www.nuget.org/packages/StockSharp.Localization.all) · [Tamil resources](https://github.com/StockSharp/StockSharp/blob/master/Localization.Langs/ta/strings.json)
