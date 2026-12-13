# Romanian language pack for StockSharp

Display StockSharp trading terms, menu labels and messages in Romanian. Add this package to the application that uses StockSharp controls or the localization API.

```shell
dotnet add package StockSharp.Localization.ro
```

## Select Romanian

StockSharp looks for language packs next to `StockSharp.Localization.dll` at startup. Set the language before creating the first view.

```csharp
using StockSharp.Localization;

LocalizedStrings.ActiveLanguage = "ro";
System.Console.WriteLine(LocalizedStrings.GetString("Buy"));
```

| Resource key | Romanian |
| --- | --- |
| `Buy` | Cumpăra |
| `Sell` | Vinde |
| `Price` | Preț |

For a single label, use `LocalizedStrings.GetString("Price", "ro")` to leave the application language unchanged.

[All language packs](https://www.nuget.org/packages/StockSharp.Localization.all) · [Romanian resources](https://github.com/StockSharp/StockSharp/blob/master/Localization.Langs/ro/strings.json)
