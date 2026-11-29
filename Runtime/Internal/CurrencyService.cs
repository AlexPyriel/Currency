using System;
using System.Collections.Generic;
using GDF.Currency.Config;
using GDF.Currency.Data;
using GDF.Currency.Messages;
using GDF.LocalDataStorage;
using MessagePipe;
using UnityEngine;
using UnityEngine.Scripting;

namespace GDF.Currency.Internal
{
    /// <summary>
    /// Default <see cref="ICurrencyService"/> implementation. Reads definitions from a
    /// <see cref="CurrencyRepository"/>, keeps an in-memory wallet that always matches the save, and publishes the
    /// outcome through MessagePipe in the order the changes happened. Unknown identifiers log a warning and are ignored.
    /// </summary>
    public sealed class CurrencyService : ICurrencyService
    {
        private readonly CurrencyRepository _repository;
        private readonly ILocalDataStorage _storage;
        private readonly IPublisher<CurrencyChangedMessage> _changedPublisher;
        private readonly IPublisher<CurrencySpendRejectedMessage> _spendRejectedPublisher;
        private readonly Dictionary<string, CurrencyWalletEntry> _wallet = new();
        private readonly Queue<Action> _pendingMessages = new();

        private bool _loaded;
        private bool _publishing;

        /// <summary>Creates the wallet service.</summary>
        /// <param name="repository">Currency definitions and default balances.</param>
        /// <param name="storage">Storage that persists <see cref="CurrencyWalletData"/>.</param>
        /// <param name="changedPublisher">Channel for <see cref="CurrencyChangedMessage"/>.</param>
        /// <param name="spendRejectedPublisher">Channel for <see cref="CurrencySpendRejectedMessage"/>.</param>
        [Preserve]
        public CurrencyService(
            CurrencyRepository repository,
            ILocalDataStorage storage,
            IPublisher<CurrencyChangedMessage> changedPublisher,
            IPublisher<CurrencySpendRejectedMessage> spendRejectedPublisher)
        {
            _repository = repository != null ? repository : throw new ArgumentNullException(nameof(repository));
            _storage = storage ?? throw new ArgumentNullException(nameof(storage));
            _changedPublisher = changedPublisher ?? throw new ArgumentNullException(nameof(changedPublisher));
            _spendRejectedPublisher = spendRejectedPublisher ?? throw new ArgumentNullException(nameof(spendRejectedPublisher));
        }

        /// <inheritdoc />
        public void Initialize()
        {
            _loaded = false;
            EnsureLoaded();
        }

        /// <inheritdoc />
        public long Get(string currencyId)
        {
            EnsureLoaded();
            return _wallet.TryGetValue(currencyId ?? string.Empty, out CurrencyWalletEntry entry) ? entry.Current : 0;
        }

        /// <inheritdoc />
        public long GetEarnedTotal(string currencyId)
        {
            EnsureLoaded();
            return _wallet.TryGetValue(currencyId ?? string.Empty, out CurrencyWalletEntry entry) ? entry.EarnedTotal : 0;
        }

        /// <inheritdoc />
        public void Set(string currencyId, long value, string reason)
        {
            RequireReason(reason);
            if (!EnsureKnown(currencyId))
                return;

            value = Math.Max(0, value);
            CurrencyWalletEntry entry = _wallet[currencyId];
            long oldValue = entry.Current;
            if (value == oldValue)
                return;

            if (value > oldValue)
                entry.EarnedTotal = SaturatingAdd(entry.EarnedTotal, value - oldValue);

            entry.Current = value;
            Commit(entry, oldValue, reason);
        }

        /// <inheritdoc />
        public void Add(string currencyId, long amount, string reason)
        {
            RequireReason(reason);
            if (amount <= 0 || !EnsureKnown(currencyId))
                return;

            CurrencyWalletEntry entry = _wallet[currencyId];
            long oldValue = entry.Current;
            entry.Current = SaturatingAdd(entry.Current, amount);
            entry.EarnedTotal = SaturatingAdd(entry.EarnedTotal, amount);
            if (entry.Current == oldValue)
                return;

            Commit(entry, oldValue, reason);
        }

        /// <inheritdoc />
        public bool Spend(string currencyId, long amount, string reason)
        {
            RequireReason(reason);
            if (amount <= 0)
                return true;

            if (!EnsureKnown(currencyId))
                return false;

            CurrencyWalletEntry entry = _wallet[currencyId];
            long oldValue = entry.Current;
            if (oldValue < amount)
            {
                Enqueue(() => _spendRejectedPublisher.Publish(new CurrencySpendRejectedMessage(currencyId, amount, oldValue, reason)));
                return false;
            }

            entry.Current -= amount;
            Commit(entry, oldValue, reason);
            return true;
        }

        /// <inheritdoc />
        public void Reset(string currencyId, string reason)
        {
            RequireReason(reason);
            if (!EnsureKnown(currencyId))
                return;

            CurrencyWalletEntry entry = _wallet[currencyId];
            long oldValue = entry.Current;
            entry.Current = 0;
            entry.EarnedTotal = 0;
            Save(entry);
            _wallet[currencyId] = entry;
            if (oldValue != 0)
                Enqueue(() => _changedPublisher.Publish(new CurrencyChangedMessage(currencyId, oldValue, 0, reason)));
        }

        private static void RequireReason(string reason)
        {
            if (string.IsNullOrEmpty(reason))
                throw new ArgumentException("A non-empty reason is required for every wallet mutation.", nameof(reason));
        }

        private static long SaturatingAdd(long value, long amount) =>
            amount > long.MaxValue - value ? long.MaxValue : value + amount;

        private void EnsureLoaded()
        {
            if (_loaded)
                return;

            _loaded = true;
            _wallet.Clear();
            if (_storage.TryLoad(out CurrencyWalletData loaded) && loaded.Entries != null)
            {
                foreach (CurrencyWalletEntry stored in loaded.Entries)
                {
                    if (string.IsNullOrEmpty(stored.CurrencyId))
                        continue;

                    CurrencyWalletEntry entry = stored;
                    entry.Current = Math.Max(0, entry.Current);
                    entry.EarnedTotal = Math.Max(0, entry.EarnedTotal);
                    _wallet[entry.CurrencyId] = entry;
                }
            }

            // Backfill entries for currencies defined in the repository but missing from the save.
            bool dirty = false;
            foreach (KeyValuePair<string, CurrencyConfig> pair in _repository.Enumerate())
            {
                if (_wallet.ContainsKey(pair.Key))
                    continue;

                long defaultValue = pair.Value != null ? Math.Max(0, pair.Value.DefaultValue) : 0;
                _wallet[pair.Key] = new CurrencyWalletEntry
                {
                    CurrencyId = pair.Key,
                    Current = defaultValue,
                    EarnedTotal = defaultValue,
                };
                dirty = true;
            }

            if (!dirty)
                return;

            try
            {
                _storage.Save(Snapshot());
            }
            catch (Exception exception)
            {
                // Defaults are reproducible from the repository; the next saved change writes them.
                Debug.LogWarning($"[Currency] Could not save the default balances: {exception.Message}");
            }
        }

        private void Commit(CurrencyWalletEntry entry, long oldValue, string reason)
        {
            Save(entry);
            _wallet[entry.CurrencyId] = entry;
            long newValue = entry.Current;
            string currencyId = entry.CurrencyId;
            Enqueue(() => _changedPublisher.Publish(new CurrencyChangedMessage(currencyId, oldValue, newValue, reason)));
        }

        private bool EnsureKnown(string currencyId)
        {
            EnsureLoaded();
            if (!string.IsNullOrEmpty(currencyId) && _wallet.ContainsKey(currencyId))
                return true;

            Debug.LogWarning($"[Currency] Unknown currency id '{currencyId}'. Add it to the CurrencyRepository and call Initialize() again.");
            return false;
        }

        // Writes the wallet with the changed entry before memory changes: a failed save throws and changes nothing.
        private void Save(CurrencyWalletEntry changed)
        {
            CurrencyWalletData payload = Snapshot();
            for (int i = 0; i < payload.Entries.Count; i++)
            {
                if (payload.Entries[i].CurrencyId == changed.CurrencyId)
                    payload.Entries[i] = changed;
            }

            _storage.Save(payload);
        }

        private CurrencyWalletData Snapshot() =>
            new CurrencyWalletData { Entries = new List<CurrencyWalletEntry>(_wallet.Values) };

        // A change made from a handler waits until the current message reached every subscriber.
        private void Enqueue(Action publish)
        {
            _pendingMessages.Enqueue(publish);
            if (_publishing)
                return;

            _publishing = true;
            try
            {
                while (_pendingMessages.Count > 0)
                {
                    Action next = _pendingMessages.Dequeue();
                    try
                    {
                        next();
                    }
                    catch (Exception exception)
                    {
                        Debug.LogException(exception);
                    }
                }
            }
            finally
            {
                _publishing = false;
            }
        }
    }
}
