using System;
using System.Collections.Generic;
using System.IO;
using GDF.ConfigRepository;
using GDF.Currency.Config;
using GDF.Currency.Messages;
using GDF.Currency.Tests.EditMode.Fakes;
using MessagePipe;
using NUnit.Framework;
using UnityEngine;
using UnityEngine.TestTools;

namespace GDF.Currency.Tests.EditMode
{
    /// <summary>Regression tests for the wallet audit (CUR-01..04).</summary>
    public sealed class CurrencyServiceAuditTests
    {
        private CurrencyRepository _repo;
        private InMemoryStorage _storage;
        private IServiceProvider _pipe;
        private List<CurrencyChangedMessage> _changed;
        private List<IDisposable> _subscriptions;

        [SetUp]
        public void SetUp()
        {
            _repo = ScriptableObject.CreateInstance<CurrencyRepository>();
            ((IConfigWriter<string, CurrencyConfig>)_repo).TrySet("gold", new CurrencyConfig());

            BuiltinContainerBuilder builder = new();
            builder.AddMessagePipe();
            builder.AddMessageBroker<CurrencyChangedMessage>();
            builder.AddMessageBroker<CurrencySpendRejectedMessage>();
            _pipe = builder.BuildServiceProvider();

            _changed = new List<CurrencyChangedMessage>();
            _subscriptions = new List<IDisposable>();
            _storage = new InMemoryStorage();
        }

        [TearDown]
        public void TearDown()
        {
            foreach (IDisposable subscription in _subscriptions)
                subscription.Dispose();

            UnityEngine.Object.DestroyImmediate(_repo);
        }

        // CUR-01
        [Test]
        public void FailedSave_SpendThrowsAndKeepsBalance()
        {
            Internal.CurrencyService service = Create();
            service.Initialize();
            service.Add("gold", 100, "seed");
            Record();
            _storage.FailSaves = true;

            Assert.Throws<IOException>(() => service.Spend("gold", 30, "shop"));

            Assert.That(service.Get("gold"), Is.EqualTo(100));
            Assert.That(_changed, Is.Empty);
        }

        // CUR-01
        [Test]
        public void FailedSave_AddThrowsAndKeepsBalance()
        {
            Internal.CurrencyService service = Create();
            service.Initialize();
            _storage.FailSaves = true;

            Assert.Throws<IOException>(() => service.Add("gold", 30, "reward"));

            Assert.That(service.Get("gold"), Is.EqualTo(0));
            Assert.That(service.GetEarnedTotal("gold"), Is.EqualTo(0));
        }

        // CUR-02
        [Test]
        public void LargeAmounts_DoNotWrapNegative()
        {
            Internal.CurrencyService service = Create();
            service.Initialize();

            service.Add("gold", int.MaxValue, "reward");
            service.Add("gold", int.MaxValue, "reward");

            long balance = service.Get("gold");
            long earned = service.GetEarnedTotal("gold");
            Assert.That(balance, Is.EqualTo(2L * int.MaxValue));
            Assert.That(earned, Is.EqualTo(2L * int.MaxValue));
        }

        // CUR-02
        [Test]
        public void BalanceStopsAtMaximum()
        {
            Internal.CurrencyService service = Create();
            service.Set("gold", long.MaxValue - 5, "seed");
            Record();

            service.Add("gold", 100, "reward");
            service.Add("gold", 100, "reward");

            Assert.That(service.Get("gold"), Is.EqualTo(long.MaxValue));
            Assert.That(service.GetEarnedTotal("gold"), Is.EqualTo(long.MaxValue));
            Assert.That(_changed, Has.Count.EqualTo(1), "An add that changes nothing publishes nothing.");
        }

        // CUR-03
        [Test]
        public void AddBeforeInitialize_IsKept()
        {
            LogAssert.ignoreFailingMessages = true;
            Internal.CurrencyService service = Create();

            service.Add("gold", 50, "early_reward");
            service.Initialize();

            Assert.That(service.Get("gold"), Is.EqualTo(50));
            Assert.That(Create().Get("gold"), Is.EqualTo(50), "The early grant reaches the save.");
        }

        // CUR-04
        [Test]
        public void ChangeMadeFromHandler_IsDeliveredAfterTheChangeThatCausedIt()
        {
            Internal.CurrencyService service = Create();
            service.Initialize();
            Subscribe(message =>
            {
                if (message.NewValue == 50)
                    service.Add("gold", 10, "bonus");
            });
            Record();

            service.Add("gold", 50, "reward");

            Assert.That(_changed, Has.Count.EqualTo(2));
            Assert.That(_changed[0].NewValue, Is.EqualTo(50));
            Assert.That(_changed[1].NewValue, Is.EqualTo(60));
        }

        private Internal.CurrencyService Create() =>
            new(_repo, _storage,
                _pipe.GetRequiredService<IPublisher<CurrencyChangedMessage>>(),
                _pipe.GetRequiredService<IPublisher<CurrencySpendRejectedMessage>>());

        private void Record() => Subscribe(_changed.Add);

        private void Subscribe(Action<CurrencyChangedMessage> handler) =>
            _subscriptions.Add(_pipe.GetRequiredService<ISubscriber<CurrencyChangedMessage>>().Subscribe(handler));
    }
}
