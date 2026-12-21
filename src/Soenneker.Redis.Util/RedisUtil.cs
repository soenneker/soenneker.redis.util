using System.Diagnostics.CodeAnalysis;
using System.Text.Json.Serialization.Metadata;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Soenneker.Enums.JsonOptions;
using Soenneker.Extensions.String;
using Soenneker.Extensions.ValueTask;
using Soenneker.Redis.Client.Abstract;
using Soenneker.Redis.Util.Abstract;
using Soenneker.Utils.BackgroundQueue.Abstract;
using Soenneker.Utils.Json;
using StackExchange.Redis;
using System;
using System.Buffers;
using System.Collections.Generic;
using System.Diagnostics.Contracts;
using System.Runtime.CompilerServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace Soenneker.Redis.Util;

public sealed partial class RedisUtil : IRedisUtil
{
    private static readonly Action<ILogger, string, TimeSpan, Exception?> _logTtl =
        LoggerMessage.Define<string, TimeSpan>(LogLevel.Debug, default, ">> REDIS: TTL for key: {key} is {timespan:c}",
            new LogDefineOptions { SkipEnabledCheck = true });

    private readonly bool _log;
    private readonly ILogger<RedisUtil> _logger;
    private readonly IRedisClient _redisClient;
    private readonly IBackgroundQueue _backgroundQueue;

    public RedisUtil(IConfiguration config, ILogger<RedisUtil> logger, IRedisClient redisClient,
        IBackgroundQueue backgroundQueue)
    {
        _log = config.GetValue<bool>("Azure:Redis:Log");
        _logger = logger;
        _redisClient = redisClient;
        _backgroundQueue = backgroundQueue;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private ValueTask<IDatabase> GetDb(CancellationToken ct)
    {
        ValueTask<ConnectionMultiplexer> vt = _redisClient.Get(ct);

        if (vt.IsCompletedSuccessfully)
            return new ValueTask<IDatabase>(vt.Result.GetDatabase());

        return AwaitSlow(vt);

        static async ValueTask<IDatabase> AwaitSlow(ValueTask<ConnectionMultiplexer> vt) =>
            (await vt.NoSync()).GetDatabase();
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static ValueTask<T> Await<T>(Task<T> task, CancellationToken ct)
    {
        // Avoid WaitAsync overhead when token is default / not cancelable
        if (!ct.CanBeCanceled)
            return new ValueTask<T>(task);

        return new ValueTask<T>(task.WaitAsync(ct));
    }

    private static ValueTask<Lease<byte>?> AwaitLease(Task<Lease<byte>?> task, CancellationToken ct)
    {
        if (!ct.CanBeCanceled || task.IsCompleted)
            return new ValueTask<Lease<byte>?>(task);

        return AwaitSlow(task, ct);

        static async ValueTask<Lease<byte>?> AwaitSlow(Task<Lease<byte>?> task, CancellationToken ct)
        {
            try
            {
                return await task.WaitAsync(ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                // Redis still owns the pending operation. Reclaim its result if the caller stops waiting.
                _ = task.ContinueWith(static completed =>
                {
                    if (completed.IsCompletedSuccessfully)
                        completed.Result?.Dispose();
                    else
                        _ = completed.Exception;
                }, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
                throw;
            }
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void LogSkipKeyEmpty([CallerMemberName] string? method = null) =>
        _logger.LogError(">> REDIS: Skipping {method} because the key is null or empty", method);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void LogSkipValueEmpty([CallerMemberName] string? method = null) =>
        _logger.LogError(">> REDIS: Skipping {method} because the redisValue is null or empty", method);

    [RequiresUnreferencedCode("Reflection-based JSON serialization requires preserved payload types. Use the overload accepting JsonTypeInfo<T> instead.")]
    [RequiresDynamicCode("Reflection-based JSON serialization may require runtime code generation. Use the overload accepting JsonTypeInfo<T> instead.")]
    public ValueTask<T?> Get<T>(string cacheKey, string? key, CancellationToken cancellationToken = default)
        where T : class
    {
        string redisKey = BuildKey(cacheKey, key);
        return Get<T>(redisKey, cancellationToken);
    }

    public ValueTask<T?> Get<T>(string cacheKey, string? key, JsonTypeInfo<T> typeInfo, CancellationToken cancellationToken = default)
        where T : class
    {
        ArgumentNullException.ThrowIfNull(typeInfo);

        string redisKey = BuildKey(cacheKey, key);
        return Get(redisKey, typeInfo, cancellationToken);
    }

    [RequiresUnreferencedCode("Reflection-based JSON serialization requires preserved payload types. Use the overload accepting JsonTypeInfo<T> instead.")]
    [RequiresDynamicCode("Reflection-based JSON serialization may require runtime code generation. Use the overload accepting JsonTypeInfo<T> instead.")]
    public async ValueTask<T?> Get<T>(string redisKey, CancellationToken cancellationToken = default) where T : class
    {
        // Fast path: read raw bytes via lease to avoid string alloc + UTF8 re-encode
        using Lease<byte>? lease = await GetLease(redisKey, cancellationToken).NoSync();

        if (lease is null)
            return null;

        try
        {
            return JsonUtil.Deserialize<T>(lease.Span);
        }
        catch (Exception e)
        {
            if (_log)
                _logger.LogError(e, ">> REDIS: Error deserializing object with key: {key}", redisKey);
            return null;
        }
    }

    public async ValueTask<T?> Get<T>(string redisKey, JsonTypeInfo<T> typeInfo, CancellationToken cancellationToken = default) where T : class
    {
        ArgumentNullException.ThrowIfNull(typeInfo);

        // Fast path: read raw bytes via lease to avoid string alloc + UTF8 re-encode
        using Lease<byte>? lease = await GetLease(redisKey, cancellationToken).NoSync();

        if (lease is null)
            return null;

        try
        {
            return JsonUtil.Deserialize(lease.Span, typeInfo);
        }
        catch (Exception e)
        {
            if (_log)
                _logger.LogError(e, ">> REDIS: Error deserializing object with key: {key}", redisKey);
            return null;
        }
    }

    [RequiresUnreferencedCode("Reflection-based JSON serialization requires preserved payload types. Use the overload accepting JsonTypeInfo<T> instead.")]
    [RequiresDynamicCode("Reflection-based JSON serialization may require runtime code generation. Use the overload accepting JsonTypeInfo<T> instead.")]
    public async ValueTask<T?> GetHash<T>(string redisKey, string field, CancellationToken cancellationToken = default)
        where T : class
    {
        using Lease<byte>? lease = await GetLease(redisKey, cancellationToken, (RedisValue)field).NoSync();
        if (lease is null)
            return null;

        try
        {
            return JsonUtil.Deserialize<T>(lease.Span);
        }
        catch (Exception e)
        {
            if (_logger.IsEnabled(LogLevel.Error))
                _logger.LogError(e, ">> REDIS: Error deserializing object with key: {key} and value: {value}", redisKey,
                    Encoding.UTF8.GetString(lease.Span));
            return null;
        }
    }

    public async ValueTask<T?> GetHash<T>(string redisKey, string field, JsonTypeInfo<T> typeInfo, CancellationToken cancellationToken = default)
        where T : class
    {
        ArgumentNullException.ThrowIfNull(typeInfo);

        using Lease<byte>? lease = await GetLease(redisKey, cancellationToken, (RedisValue)field).NoSync();
        if (lease is null)
            return null;

        try
        {
            return JsonUtil.Deserialize(lease.Span, typeInfo);
        }
        catch (Exception e)
        {
            if (_logger.IsEnabled(LogLevel.Error))
                _logger.LogError(e, ">> REDIS: Error deserializing object with key: {key} and value: {value}", redisKey,
                    Encoding.UTF8.GetString(lease.Span));
            return null;
        }
    }

    public ValueTask<string?> GetString(string cacheKey, string? key, CancellationToken cancellationToken = default)
    {
        string redisKey = BuildKey(cacheKey, key);
        return GetString(redisKey, cancellationToken);
    }

    public async ValueTask<string?> GetString(string redisKey, CancellationToken cancellationToken = default)
    {
        if (redisKey.IsNullOrEmpty())
        {
            LogSkipKeyEmpty();
            return null;
        }

        try
        {
            IDatabase db = await GetDb(cancellationToken).NoSync();

            // Get as RedisValue first; avoid extra work on miss
            RedisValue rv = await Await(db.StringGetAsync(redisKey), cancellationToken).NoSync();

            if (rv.IsNull)
            {
                if (_log && _logger.IsEnabled(LogLevel.Debug))
                    _logger.LogDebug(">> REDIS: Key {key} does not exist", redisKey);
                return null;
            }

            string? value = (string?)rv;

            if (_log && _logger.IsEnabled(LogLevel.Debug))
                _logger.LogDebug(">> REDIS: Retrieved key: {key} \r\n {result}", redisKey, value);

            return value;
        }
        catch (Exception e)
        {
            _logger.LogError(e, ">> REDIS: Error getting key: {key}", redisKey);
            return null;
        }
    }

    public async ValueTask<long?> CountExisting(IReadOnlyList<string> redisKeys, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(redisKeys);

        int count = redisKeys.Count;
        if (count == 0)
            return 0;

        RedisKey single = default;
        RedisKey[]? keys = count == 1 ? null : new RedisKey[count];

        for (var i = 0; i < count; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();

            string redisKey = redisKeys[i];

            if (redisKey.IsNullOrEmpty())
            {
                LogSkipKeyEmpty();
                return null;
            }

            if (keys is null)
                single = redisKey;
            else
                keys[i] = redisKey;
        }

        try
        {
            IDatabase db = await GetDb(cancellationToken).NoSync();
            if (keys is null)
                return await Await(db.KeyExistsAsync(single), cancellationToken).NoSync() ? 1 : 0;

            return await Await(db.KeyExistsAsync(keys), cancellationToken).NoSync();
        }
        catch (Exception e)
        {
            _logger.LogError(e, ">> REDIS: Error counting existing keys");
            return null;
        }
    }

    private async ValueTask<Lease<byte>?> GetLease(string redisKey, CancellationToken cancellationToken, RedisValue? field = null)
    {
        if (redisKey.IsNullOrEmpty())
        {
            LogSkipKeyEmpty();
            return null;
        }

        try
        {
            IDatabase db = await GetDb(cancellationToken).NoSync();

            Task<Lease<byte>?> read = field.HasValue ? db.HashGetLeaseAsync(redisKey, field.Value) : db.StringGetLeaseAsync(redisKey);
            Lease<byte>? lease = await AwaitLease(read, cancellationToken).NoSync();

            try
            {
                if (_log && _logger.IsEnabled(LogLevel.Debug))
                {
                    if (lease is null)
                        _logger.LogDebug(">> REDIS: Key {key} does not exist", redisKey);
                    else if (field.HasValue)
                        _logger.LogDebug(">> REDIS: Retrieved key: {key} \r\n {result}", redisKey, Encoding.UTF8.GetString(lease.Span));
                }
            }
            catch
            {
                lease?.Dispose();
                throw;
            }

            return lease;
        }
        catch (Exception e)
        {
            _logger.LogError(e, ">> REDIS: Error getting key: {key}", redisKey);
            return null;
        }
    }

    /// <summary>
    /// Gets hash.
    /// </summary>
    /// <param name="redisKey">The redis key.</param>
    /// <param name="field">The field.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>A task containing the result of the operation.</returns>
    public async ValueTask<string?> GetHash(string redisKey, string field,
        CancellationToken cancellationToken = default)
    {
        if (redisKey.IsNullOrEmpty())
        {
            LogSkipKeyEmpty();
            return null;
        }

        try
        {
            IDatabase db = await GetDb(cancellationToken).NoSync();

            RedisValue rv = await Await(db.HashGetAsync(redisKey, field), cancellationToken).NoSync();

            if (rv.IsNull)
            {
                if (_log && _logger.IsEnabled(LogLevel.Debug))
                    _logger.LogDebug(">> REDIS: Key {key} does not exist", redisKey);
                return null;
            }

            string? value = (string?)rv;

            if (_log && _logger.IsEnabled(LogLevel.Debug))
                _logger.LogDebug(">> REDIS: Retrieved key: {key} \r\n {result}", redisKey, value);

            return value;
        }
        catch (Exception e)
        {
            _logger.LogError(e, ">> REDIS: Error getting key: {key}", redisKey);
            return null;
        }
    }

    [RequiresUnreferencedCode("Reflection-based JSON serialization requires preserved payload types. Use the overload accepting JsonTypeInfo<T> instead.")]
    [RequiresDynamicCode("Reflection-based JSON serialization may require runtime code generation. Use the overload accepting JsonTypeInfo<T> instead.")]
    public ValueTask Set<T>(string cacheKey, string? key, T value, TimeSpan? expiration = null, bool useQueue = false,
        CancellationToken cancellationToken = default) where T : class
    {
        string redisKey = BuildKey(cacheKey, key);
        return Set(redisKey, value, expiration, useQueue, cancellationToken);
    }

    public ValueTask Set<T>(string cacheKey, string? key, T value, JsonTypeInfo<T> typeInfo, TimeSpan? expiration = null, bool useQueue = false,
        CancellationToken cancellationToken = default) where T : class
    {
        ArgumentNullException.ThrowIfNull(typeInfo);

        string redisKey = BuildKey(cacheKey, key);
        return Set(redisKey, value, typeInfo, expiration, useQueue, cancellationToken);
    }

    [RequiresUnreferencedCode("Reflection-based JSON serialization requires preserved payload types. Use the overload accepting JsonTypeInfo<T> instead.")]
    [RequiresDynamicCode("Reflection-based JSON serialization may require runtime code generation. Use the overload accepting JsonTypeInfo<T> instead.")]
    public async ValueTask Set<T>(string redisKey, T value, TimeSpan? expiration = null, bool useQueue = false,
        CancellationToken cancellationToken = default) where T : class
    {
        if (redisKey.IsNullOrEmpty())
        {
            LogSkipKeyEmpty();
            return;
        }

        RedisValue? redisValue = SerializeIntoValue((RedisKey)redisKey, value);

        if (redisValue is null)
            return;

        if (useQueue)
        {
            await _backgroundQueue
                  .QueueValueTask((util: this, key: (RedisKey)redisKey, value: redisValue.Value, exp: expiration),
                      static (s, ct) => s.util.InternalRedisValueSet(s.key, s.value, s.exp, ct), cancellationToken)
                  .NoSync();
            return;
        }

        await InternalRedisValueSet((RedisKey)redisKey, redisValue.Value, expiration, cancellationToken).NoSync();
    }

    public async ValueTask Set<T>(string redisKey, T value, JsonTypeInfo<T> typeInfo, TimeSpan? expiration = null, bool useQueue = false,
        CancellationToken cancellationToken = default) where T : class
    {
        ArgumentNullException.ThrowIfNull(typeInfo);

        if (redisKey.IsNullOrEmpty())
        {
            LogSkipKeyEmpty();
            return;
        }

        RedisValue? redisValue = SerializeIntoValue((RedisKey)redisKey, value, typeInfo);

        if (redisValue is null)
            return;

        if (useQueue)
        {
            await _backgroundQueue
                  .QueueValueTask((util: this, key: (RedisKey)redisKey, value: redisValue.Value, exp: expiration),
                      static (s, ct) => s.util.InternalRedisValueSet(s.key, s.value, s.exp, ct), cancellationToken)
                  .NoSync();
            return;
        }

        await InternalRedisValueSet((RedisKey)redisKey, redisValue.Value, expiration, cancellationToken).NoSync();
    }

    public ValueTask Set(string cacheKey, string? key, string value, TimeSpan? expiration = null, bool useQueue = false,
        CancellationToken cancellationToken = default)
    {
        string redisKey = BuildKey(cacheKey, key);
        return Set(redisKey, value, expiration, useQueue, cancellationToken);
    }

    public ValueTask Set(string redisKey, string redisValue, TimeSpan? expiration = null, bool useQueue = false,
        CancellationToken cancellationToken = default)
    {
        if (redisKey.IsNullOrEmpty())
        {
            LogSkipKeyEmpty();
            return ValueTask.CompletedTask;
        }

        if (redisValue.IsNullOrEmpty())
        {
            LogSkipValueEmpty();
            return ValueTask.CompletedTask;
        }

        if (useQueue)
        {
            return _backgroundQueue.QueueValueTask(
                (util: this, key: (RedisKey)redisKey, value: (RedisValue)redisValue, exp: expiration),
                static (s, ct) => s.util.InternalRedisValueSet(s.key, s.value, s.exp, ct), cancellationToken);
        }

        return InternalRedisValueSet((RedisKey)redisKey, (RedisValue)redisValue, expiration, cancellationToken);
    }

    [RequiresUnreferencedCode("Reflection-based JSON serialization requires preserved payload types. Use the overload accepting JsonTypeInfo<T> instead.")]
    [RequiresDynamicCode("Reflection-based JSON serialization may require runtime code generation. Use the overload accepting JsonTypeInfo<T> instead.")]
    public ValueTask<bool> SetIfNotExists<T>(string cacheKey, string? key, T value, TimeSpan? expiration = null,
        CancellationToken cancellationToken = default) where T : class
    {
        string redisKey = BuildKey(cacheKey, key);
        return SetIfNotExists(redisKey, value, expiration, cancellationToken);
    }

    public ValueTask<bool> SetIfNotExists<T>(string cacheKey, string? key, T value, JsonTypeInfo<T> typeInfo, TimeSpan? expiration = null,
        CancellationToken cancellationToken = default) where T : class
    {
        ArgumentNullException.ThrowIfNull(typeInfo);

        string redisKey = BuildKey(cacheKey, key);
        return SetIfNotExists(redisKey, value, typeInfo, expiration, cancellationToken);
    }

    [RequiresUnreferencedCode("Reflection-based JSON serialization requires preserved payload types. Use the overload accepting JsonTypeInfo<T> instead.")]
    [RequiresDynamicCode("Reflection-based JSON serialization may require runtime code generation. Use the overload accepting JsonTypeInfo<T> instead.")]
    public ValueTask<bool> SetIfNotExists<T>(string redisKey, T value, TimeSpan? expiration = null,
        CancellationToken cancellationToken = default) where T : class
    {
        if (redisKey.IsNullOrEmpty())
        {
            LogSkipKeyEmpty();
            return new ValueTask<bool>(false);
        }

        RedisValue? redisValue = SerializeIntoValue((RedisKey)redisKey, value);

        if (redisValue is null)
            return new ValueTask<bool>(false);

        return InternalRedisValueSetIfNotExists((RedisKey)redisKey, redisValue.Value, expiration, cancellationToken);
    }

    public ValueTask<bool> SetIfNotExists<T>(string redisKey, T value, JsonTypeInfo<T> typeInfo, TimeSpan? expiration = null,
        CancellationToken cancellationToken = default) where T : class
    {
        ArgumentNullException.ThrowIfNull(typeInfo);

        if (redisKey.IsNullOrEmpty())
        {
            LogSkipKeyEmpty();
            return new ValueTask<bool>(false);
        }

        RedisValue? redisValue = SerializeIntoValue((RedisKey)redisKey, value, typeInfo);

        if (redisValue is null)
            return new ValueTask<bool>(false);

        return InternalRedisValueSetIfNotExists((RedisKey)redisKey, redisValue.Value, expiration, cancellationToken);
    }

    public ValueTask<bool> SetIfNotExists(string cacheKey, string? key, string value, TimeSpan? expiration = null,
        CancellationToken cancellationToken = default)
    {
        string redisKey = BuildKey(cacheKey, key);
        return SetIfNotExists(redisKey, value, expiration, cancellationToken);
    }

    public ValueTask<bool> SetIfNotExists(string redisKey, string redisValue, TimeSpan? expiration = null,
        CancellationToken cancellationToken = default)
    {
        if (redisKey.IsNullOrEmpty())
        {
            LogSkipKeyEmpty();
            return new ValueTask<bool>(false);
        }

        if (redisValue.IsNullOrEmpty())
        {
            LogSkipValueEmpty();
            return new ValueTask<bool>(false);
        }

        return InternalRedisValueSetIfNotExists((RedisKey)redisKey, (RedisValue)redisValue, expiration,
            cancellationToken);
    }

    [RequiresUnreferencedCode("Reflection-based JSON serialization requires preserved payload types. Use the overload accepting JsonTypeInfo<T> instead.")]
    [RequiresDynamicCode("Reflection-based JSON serialization may require runtime code generation. Use the overload accepting JsonTypeInfo<T> instead.")]
    private RedisValue? SerializeIntoValue<T>(RedisKey redisKey, T value)
    {
        try
        {
            byte[] utf8 = JsonUtil.SerializeToUtf8Bytes(value!);
            RedisValue redisValue = utf8;
            return redisValue;
        }
        catch (Exception e)
        {
            _logger.LogError(e, ">> REDIS: Error serializing object with key: {key}", redisKey);
            return null;
        }
    }

    private RedisValue? SerializeIntoValue<T>(RedisKey redisKey, T value, JsonTypeInfo<T> typeInfo)
    {
        try
        {
            byte[] utf8 = JsonUtil.SerializeToUtf8Bytes(value, typeInfo);
            RedisValue redisValue = utf8;
            return redisValue;
        }
        catch (Exception e)
        {
            _logger.LogError(e, ">> REDIS: Error serializing object with key: {key}", redisKey);
            return null;
        }
    }

    private async ValueTask InternalRedisValueSet(RedisKey redisKey, RedisValue redisValue, TimeSpan? expiration,
        CancellationToken cancellationToken)
    {
        try
        {
            IDatabase db = await GetDb(cancellationToken).NoSync();

            _ = await Await(db.StringSetAsync(redisKey, redisValue, expiration, false), cancellationToken).NoSync();

            if (_log && _logger.IsEnabled(LogLevel.Debug))
            {
                string expirationStr = expiration == null ? "never" : expiration.Value.ToString("c");
                _logger.LogDebug(">> REDIS: Set key: {key} (expires in: {expiration}) \r\n {redisValue}", redisKey,
                    expirationStr, redisValue);
            }
        }
        catch (Exception e)
        {
            _logger.LogError(e, ">> REDIS: Error setting key: {key} with value: {value}", redisKey, redisValue);
        }
    }

    private async ValueTask<bool> InternalRedisValueSetIfNotExists(RedisKey redisKey, RedisValue redisValue,
        TimeSpan? expiration, CancellationToken cancellationToken)
    {
        try
        {
            IDatabase db = await GetDb(cancellationToken).NoSync();

            bool result = await Await(db.StringSetAsync(redisKey, redisValue, expiration, false, When.NotExists),
                cancellationToken).NoSync();

            if (_log && _logger.IsEnabled(LogLevel.Debug))
            {
                string expirationStr = expiration == null ? "never" : expiration.Value.ToString("c");
                _logger.LogDebug(
                    ">> REDIS: Set NX key: {key} (expires in: {expiration}) Result: {result} \r\n {redisValue}",
                    redisKey, expirationStr, result, redisValue);
            }

            return result;
        }
        catch (Exception e)
        {
            _logger.LogError(e, ">> REDIS: Error setting NX key: {key} with value: {value}", redisKey, redisValue);
            return false;
        }
    }

    public ValueTask SetHash(string redisKey, string field, string redisValue, bool useQueue = false,
        CancellationToken cancellationToken = default)
    {
        if (redisKey.IsNullOrEmpty())
        {
            LogSkipKeyEmpty();
            return ValueTask.CompletedTask;
        }

        if (redisValue.IsNullOrEmpty())
        {
            LogSkipValueEmpty();
            return ValueTask.CompletedTask;
        }

        if (useQueue)
        {
            return _backgroundQueue.QueueValueTask((util: this, key: redisKey, field, value: redisValue),
                static (s, ct) => s.util.InternalHashSet(s.key, s.field, s.value, ct), cancellationToken);
        }

        return InternalHashSet(redisKey, field, redisValue, cancellationToken);
    }

    private async ValueTask InternalHashSet(string redisKey, string field, string redisValue,
        CancellationToken cancellationToken)
    {
        try
        {
            IDatabase db = await GetDb(cancellationToken).NoSync();

            await Await(db.HashSetAsync(redisKey, field, redisValue), cancellationToken).NoSync();

            if (_log && _logger.IsEnabled(LogLevel.Debug))
                _logger.LogDebug(">> REDIS: Set HASH key: {key} \r\n {redisValue}", redisKey, redisValue);
        }
        catch (Exception e)
        {
            _logger.LogError(e, ">> REDIS: Error setting key: {key}", redisKey);
        }
    }

    public ValueTask Remove(string cacheKey, string? key, bool useQueue = false,
        CancellationToken cancellationToken = default)
    {
        string redisKey = BuildKey(cacheKey, key);
        return Remove(redisKey, useQueue, cancellationToken);
    }

    public ValueTask Remove(string redisKey, bool useQueue = false, CancellationToken cancellationToken = default)
    {
        if (redisKey.IsNullOrEmpty())
        {
            LogSkipKeyEmpty();
            return ValueTask.CompletedTask;
        }

        if (useQueue)
        {
            return _backgroundQueue.QueueValueTask((util: this, key: redisKey),
                static (s, ct) => s.util.InternalKeyDelete(s.key, ct), cancellationToken);
        }

        return InternalKeyDelete(redisKey, cancellationToken);
    }

    private async ValueTask InternalKeyDelete(string redisKey, CancellationToken cancellationToken)
    {
        try
        {
            IDatabase db = await GetDb(cancellationToken).NoSync();

            _ = await Await(db.KeyDeleteAsync(redisKey), cancellationToken).NoSync();

            if (_log && _logger.IsEnabled(LogLevel.Debug))
                _logger.LogDebug(">> REDIS: Removed key: {key}", redisKey);
        }
        catch (Exception e)
        {
            _logger.LogError(e, ">> REDIS: Error removing key: {key}", redisKey);
        }
    }

    public ValueTask<bool> RemoveIfEqual(string cacheKey, string? key, string expectedValue, CancellationToken cancellationToken = default)
    {
        string redisKey = BuildKey(cacheKey, key);
        return RemoveIfEqual(redisKey, expectedValue, cancellationToken);
    }

    public ValueTask<bool> RemoveIfEqual(string redisKey, string expectedValue, CancellationToken cancellationToken = default)
    {
        if (redisKey.IsNullOrEmpty())
        {
            LogSkipKeyEmpty();
            return new ValueTask<bool>(false);
        }

        if (expectedValue.IsNullOrEmpty())
        {
            LogSkipValueEmpty();
            return new ValueTask<bool>(false);
        }

        return InternalKeyDeleteIfEqual((RedisKey) redisKey, (RedisValue) expectedValue, cancellationToken);
    }

    private async ValueTask<bool> InternalKeyDeleteIfEqual(RedisKey redisKey, RedisValue expectedValue, CancellationToken cancellationToken)
    {
        try
        {
            IDatabase db = await GetDb(cancellationToken).NoSync();
            bool removed = await Atomics.RedisAtomics.CompareDelete(db, redisKey, expectedValue, cancellationToken).ConfigureAwait(false);

            if (_log && _logger.IsEnabled(LogLevel.Debug))
                _logger.LogDebug(">> REDIS: Removed key if equal: {key}. Result: {result}", redisKey, removed);

            return removed;
        }
        catch (Exception e)
        {
            _logger.LogError(e, ">> REDIS: Error removing key if equal: {key}", redisKey);
            return false;
        }
    }

    public ValueTask<long?> Decrement(string cacheKey, string? key, long delta = 1, bool useQueue = false,
        CancellationToken cancellationToken = default)
    {
        string redisKey = BuildKey(cacheKey, key);
        return Decrement(redisKey, delta, useQueue, cancellationToken);
    }

    public async ValueTask<long?> Decrement(string redisKey, long delta = 1, bool useQueue = false,
        CancellationToken cancellationToken = default)
    {
        if (redisKey.IsNullOrEmpty())
        {
            _logger.LogError(">> REDIS: Skipping Decrement because the key is null or empty");
            return null;
        }

        if (useQueue)
        {
            // fire-and-forget; queued path does not return result
            await _backgroundQueue.QueueValueTask((util: this, key: redisKey, delta),
                                      static (s, ct) => s.util.InternalStringDecrementNoThrow(s.key, s.delta, ct),
                                      cancellationToken)
                                  .NoSync();

            return null;
        }

        return await InternalStringDecrement(redisKey, delta, cancellationToken).NoSync();
    }

    /// <summary>
    /// Queued path: no returned result; no async state machine inside delegate.
    /// </summary>
    private async ValueTask InternalStringDecrementNoThrow(string redisKey, long delta,
        CancellationToken cancellationToken)
    {
        try
        {
            IDatabase db = await GetDb(cancellationToken).NoSync();

            long newValue = await Await(db.StringDecrementAsync(redisKey, delta), cancellationToken).NoSync();

            if (_log && _logger.IsEnabled(LogLevel.Debug))
                _logger.LogDebug(">> REDIS: Decremented key: {key} by {delta}. New value: {newValue}", redisKey, delta,
                    newValue);
        }
        catch (Exception e)
        {
            _logger.LogError(e, ">> REDIS: Error decrementing key: {key} by {delta}", redisKey, delta);
        }
    }

    /// <summary>
    /// Direct path: returns new long value (or null on error).
    /// </summary>
    private async ValueTask<long?> InternalStringDecrement(string redisKey, long delta,
        CancellationToken cancellationToken)
    {
        try
        {
            IDatabase db = await GetDb(cancellationToken).NoSync();

            long newValue = await Await(db.StringDecrementAsync(redisKey, delta), cancellationToken).NoSync();

            if (_log && _logger.IsEnabled(LogLevel.Debug))
                _logger.LogDebug(">> REDIS: Decremented key: {key} by {delta}. New value: {newValue}", redisKey, delta,
                    newValue);

            return newValue;
        }
        catch (Exception e)
        {
            _logger.LogError(e, ">> REDIS: Error decrementing key: {key} by {delta}", redisKey, delta);
            return null;
        }
    }

    public ValueTask<long?> Increment(string cacheKey, string? key, long delta = 1, bool useQueue = false,
        CancellationToken cancellationToken = default)
    {
        string redisKey = BuildKey(cacheKey, key);
        return Increment(redisKey, delta, useQueue, cancellationToken);
    }

    public async ValueTask<long?> Increment(string redisKey, long delta = 1, bool useQueue = false,
        CancellationToken cancellationToken = default)
    {
        if (redisKey.IsNullOrEmpty())
        {
            _logger.LogError(">> REDIS: Skipping Increment because the key is null or empty");
            return null;
        }

        if (useQueue)
        {
            await _backgroundQueue.QueueValueTask((util: this, key: redisKey, delta),
                                      static (s, ct) => s.util.InternalStringIncrementNoThrow(s.key, s.delta, ct),
                                      cancellationToken)
                                  .NoSync();

            return null;
        }

        return await InternalStringIncrement(redisKey, delta, cancellationToken).NoSync();
    }

    private async ValueTask InternalStringIncrementNoThrow(string redisKey, long delta,
        CancellationToken cancellationToken)
    {
        try
        {
            IDatabase db = await GetDb(cancellationToken).NoSync();

            long newValue = await Await(db.StringIncrementAsync(redisKey, delta), cancellationToken).NoSync();

            if (_log && _logger.IsEnabled(LogLevel.Debug))
                _logger.LogDebug(">> REDIS: Incremented key: {key} by {delta}. New value: {newValue}", redisKey, delta,
                    newValue);
        }
        catch (Exception e)
        {
            _logger.LogError(e, ">> REDIS: Error incrementing key: {key} by {delta}", redisKey, delta);
        }
    }

    private async ValueTask<long?> InternalStringIncrement(string redisKey, long delta,
        CancellationToken cancellationToken)
    {
        try
        {
            IDatabase db = await GetDb(cancellationToken).NoSync();

            long newValue = await Await(db.StringIncrementAsync(redisKey, delta), cancellationToken).NoSync();

            if (_log && _logger.IsEnabled(LogLevel.Debug))
                _logger.LogDebug(">> REDIS: Incremented key: {key} by {delta}. New value: {newValue}", redisKey, delta,
                    newValue);

            return newValue;
        }
        catch (Exception e)
        {
            _logger.LogError(e, ">> REDIS: Error incrementing key: {key} by {delta}", redisKey, delta);
            return null;
        }
    }

    public ValueTask<bool> Expire(string cacheKey, string? key, TimeSpan? expiration, bool useQueue = false,
        CancellationToken cancellationToken = default)
    {
        string redisKey = BuildKey(cacheKey, key);
        return Expire(redisKey, expiration, useQueue, cancellationToken);
    }

    public async ValueTask<bool> Expire(string redisKey, TimeSpan? expiration, bool useQueue = false,
        CancellationToken cancellationToken = default)
    {
        if (redisKey.IsNullOrEmpty())
        {
            _logger.LogError(">> REDIS: Skipping Expire because the key is null or empty");
            return false;
        }

        if (expiration == null)
        {
            _logger.LogError(">> REDIS: Skipping Expire because the expiration is null");
            return false;
        }

        if (useQueue)
        {
            await _backgroundQueue.QueueValueTask((util: this, key: redisKey, exp: expiration),
                static (s, ct) => s.util.InternalKeyExpireNoThrow(s.key, s.exp, ct), cancellationToken).NoSync();

            return false;
        }

        return await InternalKeyExpire(redisKey, expiration, cancellationToken).NoSync();
    }

    private async ValueTask InternalKeyExpireNoThrow(string redisKey, TimeSpan? expiration,
        CancellationToken cancellationToken)
    {
        try
        {
            IDatabase db = await GetDb(cancellationToken).NoSync();

            bool result = await Await(db.KeyExpireAsync(redisKey, expiration), cancellationToken).NoSync();

            if (_log && _logger.IsEnabled(LogLevel.Debug))
            {
                string expirationStr = expiration!.Value.ToString("c");
                _logger.LogDebug(">> REDIS: Set expiration on key: {key} (expires in: {timespan}) Result: {result}",
                    redisKey, expirationStr, result);
            }
        }
        catch (Exception e)
        {
            _logger.LogError(e, ">> REDIS: Error setting expiration on key: {key}", redisKey);
        }
    }

    private async ValueTask<bool> InternalKeyExpire(string redisKey, TimeSpan? expiration,
        CancellationToken cancellationToken)
    {
        try
        {
            IDatabase db = await GetDb(cancellationToken).NoSync();

            bool result = await Await(db.KeyExpireAsync(redisKey, expiration), cancellationToken).NoSync();

            if (_log && _logger.IsEnabled(LogLevel.Debug))
            {
                string expirationStr = expiration!.Value.ToString("c");
                _logger.LogDebug(">> REDIS: Set expiration on key: {key} (expires in: {timespan}) Result: {result}",
                    redisKey, expirationStr, result);
            }

            return result;
        }
        catch (Exception e)
        {
            _logger.LogError(e, ">> REDIS: Error setting expiration on key: {key}", redisKey);
            return false;
        }
    }

    public ValueTask<bool> ExpireIfEqual(string cacheKey, string? key, string expectedValue, TimeSpan expiration,
        CancellationToken cancellationToken = default)
    {
        string redisKey = BuildKey(cacheKey, key);
        return ExpireIfEqual(redisKey, expectedValue, expiration, cancellationToken);
    }

    public ValueTask<bool> ExpireIfEqual(string redisKey, string expectedValue, TimeSpan expiration,
        CancellationToken cancellationToken = default)
    {
        if (redisKey.IsNullOrEmpty())
        {
            LogSkipKeyEmpty();
            return new ValueTask<bool>(false);
        }

        if (expectedValue.IsNullOrEmpty())
        {
            LogSkipValueEmpty();
            return new ValueTask<bool>(false);
        }

        if (expiration <= TimeSpan.Zero)
        {
            _logger.LogError(">> REDIS: Skipping ExpireIfEqual because the expiration is not greater than zero");
            return new ValueTask<bool>(false);
        }

        return InternalKeyExpireIfEqual((RedisKey) redisKey, (RedisValue) expectedValue, expiration, cancellationToken);
    }

    private async ValueTask<bool> InternalKeyExpireIfEqual(RedisKey redisKey, RedisValue expectedValue, TimeSpan expiration,
        CancellationToken cancellationToken)
    {
        try
        {
            IDatabase db = await GetDb(cancellationToken).NoSync();
            bool renewed = await Atomics.RedisAtomics.CompareExpire(db, redisKey, expectedValue, expiration, cancellationToken).ConfigureAwait(false);

            if (_log && _logger.IsEnabled(LogLevel.Debug))
                _logger.LogDebug(">> REDIS: Set expiration on key if equal: {key}. Result: {result}", redisKey, renewed);

            return renewed;
        }
        catch (Exception e)
        {
            _logger.LogError(e, ">> REDIS: Error setting expiration on key if equal: {key}", redisKey);
            return false;
        }
    }

    public ValueTask<TimeSpan?> GetTimeToLive(string cacheKey, string? key,
        CancellationToken cancellationToken = default)
    {
        string redisKey = BuildKey(cacheKey, key);
        return GetTimeToLive(redisKey, cancellationToken);
    }

    public async ValueTask<TimeSpan?> GetTimeToLive(string redisKey, CancellationToken cancellationToken = default)
    {
        if (redisKey.IsNullOrEmpty())
        {
            _logger.LogError(">> REDIS: Skipping GetTimeToLive because the key is null or empty");
            return null;
        }

        try
        {
            IDatabase db = await GetDb(cancellationToken).NoSync();

            TimeSpan? ttl = await Await(db.KeyTimeToLiveAsync(redisKey), cancellationToken).NoSync();

            if (_log && _logger.IsEnabled(LogLevel.Debug))
            {
                if (ttl == null)
                    _logger.LogDebug(">> REDIS: Key {key} does not exist or has no expiration", redisKey);
                else
                    _logTtl(_logger, redisKey, ttl.Value, null);
            }

            return ttl;
        }
        catch (Exception e)
        {
            _logger.LogError(e, ">> REDIS: Error getting TTL for key: {key}", redisKey);
            return null;
        }
    }

    private static readonly SearchValues<char> _unreserved = SearchValues.Create("abcdefghijklmnopqrstuvwxyzABCDEFGHIJKLMNOPQRSTUVWXYZ0123456789-._~");

    /// <summary>
    /// Escapes the keys for safety.
    /// </summary>
    /// <param name="cacheKey">Base cache key used to build the Redis key.</param>
    /// <param name="key">Optional child key appended to the base cache key; null targets the base key itself.</param>
    /// <returns>The text produced by build Key.</returns>
    [Pure]
    public static string BuildKey(string cacheKey, string? key)
    {
        if (key == null)
            return cacheKey;

        if (!key.AsSpan().ContainsAnyExcept(_unreserved))
            return string.Concat(cacheKey, ":", key);

        return EscapeKeys(cacheKey, key, null, null);
    }

    /// <summary>
    /// Escapes the keys for safety.
    /// </summary>
    /// <param name="cacheKey">Base cache key used to build the Redis key.</param>
    /// <param name="key1">Key for the build key operation.</param>
    /// <param name="key2">Key for the build key operation.</param>
    /// <returns>The text produced by build Key.</returns>
    [Pure]
    public static string BuildKey(string cacheKey, string? key1, string? key2)
    {
        return BuildKey(cacheKey, key1, key2, null);
    }

    /// <summary>
    /// Escapes the keys for safety.
    /// </summary>
    /// <param name="cacheKey">Base cache key used to build the Redis key.</param>
    /// <param name="key1">Key for the build key operation.</param>
    /// <param name="key2">Key for the build key operation.</param>
    /// <param name="key3">Key for the build key operation.</param>
    /// <returns>The text produced by build Key.</returns>
    [Pure]
    public static string BuildKey(string cacheKey, string? key1, string? key2, string? key3)
    {
        if (key2 is null && key3 is null)
            return BuildKey(cacheKey, key1);

        if (!key1.AsSpan().ContainsAnyExcept(_unreserved) && !key2.AsSpan().ContainsAnyExcept(_unreserved) &&
            !key3.AsSpan().ContainsAnyExcept(_unreserved))
            return BuildEscapedKey(cacheKey, key1, key2, key3);

        return EscapeKeys(cacheKey, key1, key2, key3);
    }

    private static string EscapeKeys(string cacheKey, string? key1, string? key2, string? key3)
    {
        Span<char> suffix = stackalloc char[256];
        int offset = 0;
        if (TryAppend(suffix, ref offset, key1) && TryAppend(suffix, ref offset, key2) && TryAppend(suffix, ref offset, key3))
            return string.Concat(cacheKey, suffix[..offset]);

        return BuildEscapedKey(cacheKey, key1?.ToEscaped(), key2?.ToEscaped(), key3?.ToEscaped());

        static bool TryAppend(Span<char> suffix, ref int offset, string? key)
        {
            if (key is null)
                return true;
            if (offset == suffix.Length || !Uri.TryEscapeDataString(key, suffix[(offset + 1)..], out int written))
                return false;

            suffix[offset] = ':';
            offset += written + 1;
            return true;
        }
    }

    private static string BuildEscapedKey(string cacheKey, string? key1, string? key2, string? key3)
    {
        if (key1 is null && key2 is null && key3 is null)
            return cacheKey;

        int length = cacheKey.Length + (key1 is null ? 0 : key1.Length + 1) +
                     (key2 is null ? 0 : key2.Length + 1) + (key3 is null ? 0 : key3.Length + 1);
        return string.Create(length, (cacheKey, key1, key2, key3), static (destination, state) =>
        {
            state.cacheKey.AsSpan().CopyTo(destination);
            int offset = state.cacheKey.Length;
            Append(destination, ref offset, state.key1);
            Append(destination, ref offset, state.key2);
            Append(destination, ref offset, state.key3);
        });

        static void Append(Span<char> destination, ref int offset, string? key)
        {
            if (key is null)
                return;

            destination[offset++] = ':';
            key.AsSpan().CopyTo(destination[offset..]);
            offset += key.Length;
        }
    }

}
