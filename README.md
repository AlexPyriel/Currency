# GDF Currency

Multi-currency wallet service for Unity. Config lives in `com.gdf.config-repository`;
state persists through `com.gdf.local-data-storage`. Soft / hard / premium currencies
with earned-total tracking for analytics and achievements.

Package name: `com.gdf.currency`
Assembly name: `GDF.Currency`

## Features

- `ICurrencyService` facade: `Get`, `GetEarnedTotal`, `Set`, `Add`, `Spend` (returns bool), `Reset` + `Initialize`.
- MessagePipe messages: `CurrencyChangedMessage` (old/new value, delta, reason) on every balance change and
  `CurrencySpendRejectedMessage` on every refused spend.
- Every mutation takes a mandatory `reason` string for analytics and debugging.
- Design-time definitions in a `CurrencyRepository` SO: id, display name, icon, default value, rarity.
- Persistent wallet (`Current`, `EarnedTotal`) through `com.gdf.local-data-storage`. Amounts are `long`; balances
  never go below zero and stop at `long.MaxValue`.
- Every change is saved before it applies: when the save fails, the balance stays as it was and the storage exception
  reaches the caller, so a purchase is not completed with unsaved money.
- The first call loads the wallet, so currency granted before `Initialize` is kept.
- A change made from a message handler is published after the message that caused it.
- Starter kit friendly: an empty repository means "no currencies registered", and the service becomes a safe no-op surface.
- VContainer installer; public `sealed` `CurrencyService` for any other DI container.

## Requirements

- Unity `6000.0+`
- `com.gdf.config-repository` `4.0.0+`
- `com.gdf.local-data-storage` `6.0.0+`
- `com.cysharp.messagepipe` `1.8.2+` (required). The host registers MessagePipe once at its composition root;
  the package installer does not.
- `jp.hadashikick.vcontainer` and `com.cysharp.messagepipe.vcontainer` when using the bundled installer.

## Installation (UPM via Git)

Add the package and its git-hosted dependencies to `Packages/manifest.json`. Package Manager reads only version
numbers from a package's own `dependencies`, so it cannot fetch git-hosted ones by itself; skip lines the project
already has:

```json
"com.gdf.currency": "https://github.com/AlexPyriel/Currency.git#v6.0.0",
"com.gdf.config-repository": "https://github.com/AlexPyriel/ConfigRepository.git#v4.0.0",
"com.gdf.local-data-storage": "https://github.com/AlexPyriel/LocalDataStorage.git#v6.0.0",
"com.cysharp.unitask": "https://github.com/Cysharp/UniTask.git?path=src/UniTask/Assets/Plugins/UniTask#2.5.11",
"com.cysharp.messagepipe": "https://github.com/Cysharp/MessagePipe.git?path=src/MessagePipe.Unity/Assets/Plugins/MessagePipe#1.8.2"
```

`AYellowpaper.SerializedCollections` is required as well: see the `com.gdf.config-repository` README.

For development tracking (not recommended for production), use `#main` instead of a tag.

You can also install it from Unity Package Manager:

- `Window -> Package Manager -> + -> Add package from git URL...`
- `https://github.com/AlexPyriel/Currency.git#v6.0.0`

## Usage

### 1. Author a currency repository

`Create -> GDF -> Currency -> Currency Repository`. Add entries (`gold`, `gems`, `energy`) with
default values and icons.

### 2. Register the service

```csharp
using GDF.Currency.Installers.VContainer;
using GDF.LocalDataStorage.Installers.VContainer;
using MessagePipe;
using VContainer;

protected override void Configure(IContainerBuilder builder)
{
    builder.RegisterMessagePipe();      // once per application, in the root scope
    new LocalDataStorageVContainerInstaller().WithFileBackend().Install(builder);
    new CurrencyVContainerInstaller(_currencyRepository).Install(builder);
}
```

### 3. Initialize at startup

```csharp
using GDF.Currency;
using VContainer.Unity;

public sealed class BootstrapEntryPoint : IStartable
{
    [Inject] private readonly ICurrencyService _wallet;

    public void Start() => _wallet.Initialize();
}
```

### 4. Use from gameplay

```csharp
using GDF.Currency;

_wallet.Add("gold", 50, "level_reward");

if (_wallet.Spend("gems", 10, "revive"))
    GrantRevive();

long goldSinceStart = _wallet.GetEarnedTotal("gold");
```

### 5. React to changes

State is read with queries (`Get`, `GetEarnedTotal`); facts arrive as messages. Subscribe through
`ISubscriber<T>` and dispose the subscription with its owner:

```csharp
using GDF.Currency.Messages;
using MessagePipe;

_subscription = _currencyChanged.Subscribe(message =>
{
    if (message.CurrencyId == "gold")
        _goldLabel.text = message.NewValue.ToString();
});

_spendRejected.Subscribe(message => _shop.OfferPack(message.CurrencyId, message.Requested - message.Available));
```

`CurrencyChangedMessage` is published after the wallet is persisted, only when the balance actually changes;
`Initialize` publishes nothing. `CurrencySpendRejectedMessage` is published only for insufficient funds, not for
unknown identifiers or non-positive amounts. Messages go out one at a time in the order of the changes; a subscriber
exception is logged and does not reach the mutating call, and the remaining messages are still delivered.

## Upgrading from 5.x

- Update `com.gdf.config-repository` to 4.0.0 and `com.gdf.local-data-storage` to 6.0.0; the Currency API does not
  change. Code that filled a `CurrencyRepository` through `TrySet` in tests writes through
  `IConfigWriter<string, CurrencyConfig>` now (editor only).

## Assembly Definition Notes

`GDF.Currency` is a dedicated runtime assembly that depends on `GDF.ConfigRepository`,
`GDF.LocalDataStorage` and `MessagePipe`. The VContainer installer lives in
`GDF.Currency.Installers.VContainer` and compiles only when `jp.hadashikick.vcontainer` is installed.
`GDF.Currency.Internal.CurrencyService` is `public sealed` so any container can construct it.

## Using with Zenject / Reflex

The package ships only a VContainer installer. Other containers bind the public service type and provide
the two message brokers.

Zenject (`MessagePipe.Zenject`, in the `ProjectContext` installer):

```csharp
using GDF.Currency;
using GDF.Currency.Internal;
using GDF.Currency.Messages;
using MessagePipe;

MessagePipeOptions options = Container.BindMessagePipe();
Container.BindMessageBroker<CurrencyChangedMessage>(options);
Container.BindMessageBroker<CurrencySpendRejectedMessage>(options);

Container.BindInstance(_currencyRepository);
Container.Bind<ICurrencyService>().To<CurrencyService>().AsSingle();
```

Reflex (MessagePipe's built-in container provides the brokers):

```csharp
using System;
using GDF.Currency;
using GDF.Currency.Internal;
using GDF.Currency.Messages;
using MessagePipe;

BuiltinContainerBuilder pipe = new BuiltinContainerBuilder();
pipe.AddMessagePipe();
pipe.AddMessageBroker<CurrencyChangedMessage>();
pipe.AddMessageBroker<CurrencySpendRejectedMessage>();
IServiceProvider provider = pipe.BuildServiceProvider();

builder.AddSingleton(provider.GetRequiredService<IPublisher<CurrencyChangedMessage>>(), typeof(IPublisher<CurrencyChangedMessage>));
builder.AddSingleton(provider.GetRequiredService<ISubscriber<CurrencyChangedMessage>>(), typeof(ISubscriber<CurrencyChangedMessage>));
builder.AddSingleton(provider.GetRequiredService<IPublisher<CurrencySpendRejectedMessage>>(), typeof(IPublisher<CurrencySpendRejectedMessage>));
builder.AddSingleton(provider.GetRequiredService<ISubscriber<CurrencySpendRejectedMessage>>(), typeof(ISubscriber<CurrencySpendRejectedMessage>));

builder.AddSingleton(_currencyRepository, typeof(CurrencyRepository));
builder.AddSingleton(typeof(CurrencyService), typeof(ICurrencyService));
```

Both snippets assume `ILocalDataStorage` is bound as shown in the `com.gdf.local-data-storage` README.

## License

MIT. See `LICENSE.md`.
