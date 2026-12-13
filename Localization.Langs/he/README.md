# Hebrew language pack for StockSharp

Display StockSharp trading terms, menu labels and messages in Hebrew. Add this package to the application that uses StockSharp controls or the localization API.

```shell
dotnet add package StockSharp.Localization.he
```

## Select Hebrew

StockSharp looks for language packs next to `StockSharp.Localization.dll` at startup. Set the language before creating the first view.

```csharp
using StockSharp.Localization;

LocalizedStrings.ActiveLanguage = "he";
System.Console.WriteLine(LocalizedStrings.GetString("Buy"));
```

| Resource key | Hebrew |
| --- | --- |
| `Buy` | קנה |
| `Sell` | מכור |
| `Price` | מחיר |

For a single label, use `LocalizedStrings.GetString("Price", "he")` to leave the application language unchanged.

[All language packs](https://www.nuget.org/packages/StockSharp.Localization.all) · [Hebrew resources](https://github.com/StockSharp/StockSharp/blob/master/Localization.Langs/he/strings.json)
