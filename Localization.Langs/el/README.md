# Greek language pack for StockSharp

Display StockSharp trading terms, menu labels and messages in Greek. Add this package to the application that uses StockSharp controls or the localization API.

```shell
dotnet add package StockSharp.Localization.el
```

## Select Greek

StockSharp looks for language packs next to `StockSharp.Localization.dll` at startup. Set the language before creating the first view.

```csharp
using StockSharp.Localization;

LocalizedStrings.ActiveLanguage = "el";
System.Console.WriteLine(LocalizedStrings.GetString("Buy"));
```

| Resource key | Greek |
| --- | --- |
| `Buy` | Αγορά |
| `Sell` | Πώληση |
| `Price` | Τιμή |

For a single label, use `LocalizedStrings.GetString("Price", "el")` to leave the application language unchanged.

[All language packs](https://www.nuget.org/packages/StockSharp.Localization.all) · [Greek resources](https://github.com/StockSharp/StockSharp/blob/master/Localization.Langs/el/strings.json)
