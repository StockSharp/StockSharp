# Punjabi language pack for StockSharp

Display StockSharp trading terms, menu labels and messages in Punjabi. Add this package to the application that uses StockSharp controls or the localization API.

```shell
dotnet add package StockSharp.Localization.pa
```

## Select Punjabi

StockSharp looks for language packs next to `StockSharp.Localization.dll` at startup. Set the language before creating the first view.

```csharp
using StockSharp.Localization;

LocalizedStrings.ActiveLanguage = "pa";
System.Console.WriteLine(LocalizedStrings.GetString("Buy"));
```

| Resource key | Punjabi |
| --- | --- |
| `Buy` | ਖਰੀਦੋ |
| `Sell` | ਵੇਚੋ |
| `Price` | ਕੀਮਤ |

For a single label, use `LocalizedStrings.GetString("Price", "pa")` to leave the application language unchanged.

[All language packs](https://www.nuget.org/packages/StockSharp.Localization.all) · [Punjabi resources](https://github.com/StockSharp/StockSharp/blob/master/Localization.Langs/pa/strings.json)
