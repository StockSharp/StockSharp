# Tagalog language pack for StockSharp

Display StockSharp trading terms, menu labels and messages in Tagalog. Add this package to the application that uses StockSharp controls or the localization API.

```shell
dotnet add package StockSharp.Localization.tl
```

## Select Tagalog

StockSharp looks for language packs next to `StockSharp.Localization.dll` at startup. Set the language before creating the first view.

```csharp
using StockSharp.Localization;

LocalizedStrings.ActiveLanguage = "tl";
System.Console.WriteLine(LocalizedStrings.GetString("Buy"));
```

| Resource key | Tagalog |
| --- | --- |
| `Buy` | Bumili |
| `Sell` | Magbenta |
| `Price` | Presyo |

For a single label, use `LocalizedStrings.GetString("Price", "tl")` to leave the application language unchanged.

[All language packs](https://www.nuget.org/packages/StockSharp.Localization.all) · [Tagalog resources](https://github.com/StockSharp/StockSharp/blob/master/Localization.Langs/tl/strings.json)
