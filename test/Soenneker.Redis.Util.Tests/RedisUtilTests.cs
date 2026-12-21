using System.Collections.Generic;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using AwesomeAssertions;
using Microsoft.Extensions.Logging;
using Soenneker.Extensions.String;
using Soenneker.Redis.Util.Abstract;
using Soenneker.Redis.Util.Tests.Dtos;
using Soenneker.Tests.HostedUnit;
using StackExchange.Redis;


namespace Soenneker.Redis.Util.Tests;

[ClassDataSource<Host>(Shared = SharedType.PerTestSession)]
public class RedisUtilTests : HostedUnitTest
{
    private readonly IRedisUtil _util;

    public RedisUtilTests(Host host) : base(host)
    {
        _util = Resolve<IRedisUtil>();
    }

    [Test]
    public void BuildKey_preserves_separators_and_escapes_each_present_segment()
    {
        RedisUtil.BuildKey("root", null, "", "a:b").Should().Be("root::a%3Ab");
        RedisUtil.BuildKey("root", "a/b", "x y", "%").Should().Be("root:a%2Fb:x%20y:%25");
        RedisUtil.BuildKey("root", "a-._~0").Should().Be("root:a-._~0");
        RedisUtil.BuildKey("root", "\u00e9").Should().Be("root:%C3%A9");
        RedisUtil.BuildKey("root", null).Should().Be("root");
    }

    [Test]
    public void BuildKey_preserves_long_segments_across_buffer_boundary()
    {
        string key = new string('x', 255);
        RedisUtil.BuildKey("root", key, "", "/").Should().Be("root:" + key + "::%2F");
        string longKey = new string(':', 300);
        RedisUtil.BuildKey("root", longKey).Should().Be("root:" + longKey.ToEscaped());
    }

    [Test]
    public async ValueTask Set_item_should_exist(CancellationToken cancellationToken)
    {
        string key = Faker.Random.AlphaNumeric(20);
        string? value = Faker.Random.AlphaNumeric(20);

        await _util.Set("test", key, value, cancellationToken: cancellationToken);

        Logger.LogInformation("Testing");

        string? rtnValue = await _util.GetString("test", key, cancellationToken);
        rtnValue.Should().Be(value);
    }

    [Test]
    public async ValueTask Set_without_key_should_resolve_with_get(CancellationToken cancellationToken)
    {
        await _util.Set("test", null, "1", cancellationToken: cancellationToken);

        string? rtnValue = await _util.GetString("test", cancellationToken);

        rtnValue.Should().Be("1");
    }

    [Test]
    public async ValueTask CountExisting_should_count_keys_in_one_operation(CancellationToken cancellationToken)
    {
        string first = $"test:{Faker.Random.AlphaNumeric(20)}";
        string second = $"test:{Faker.Random.AlphaNumeric(20)}";
        string missing = $"test:{Faker.Random.AlphaNumeric(20)}";

        await _util.Set(first, "1", cancellationToken: cancellationToken);
        await _util.Set(second, "1", cancellationToken: cancellationToken);

        (await _util.CountExisting([first], cancellationToken)).Should().Be(1);
        (await _util.CountExisting([missing], cancellationToken)).Should().Be(0);
        (await _util.CountExisting([first, first], cancellationToken)).Should().Be(2);
        long? count = await _util.CountExisting(new List<string> {first, second, missing}, cancellationToken);

        count.Should().Be(2);

        await _util.Remove(first, cancellationToken: cancellationToken);
        await _util.Remove(second, cancellationToken: cancellationToken);
    }

    [Test]
    public async ValueTask Set_json_item_should_exist(CancellationToken cancellationToken)
    {
        var doc = AutoFaker.Generate<TestDocument>();
        await _util.Set("test", doc.Id, doc, cancellationToken: cancellationToken);

        var result = await _util.Get<TestDocument>("test", doc.Id, cancellationToken);
        result.Should().NotBeNull();
        result!.CreatedAt.Should().Be(doc.CreatedAt);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async ValueTask Json_operations_should_use_supplied_metadata(bool composedKey, CancellationToken cancellationToken)
    {
        var doc = AutoFaker.Generate<TestDocument>();
        string key = Faker.Random.AlphaNumeric(20);
        string redisKey = RedisUtil.BuildKey("test:metadata", key);
        string hashKey = $"{redisKey}:hash";
        var context = new TestJsonContext(new JsonSerializerOptions(JsonSerializerDefaults.Web)
        {
            PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower
        });
        var typeInfo = context.TestDocument;

        try
        {
            bool added = composedKey
                ? await _util.SetIfNotExists("test:metadata", key, doc, typeInfo, cancellationToken: cancellationToken)
                : await _util.SetIfNotExists(redisKey, doc, typeInfo, cancellationToken: cancellationToken);
            added.Should().BeTrue();

            var replacement = AutoFaker.Generate<TestDocument>();
            bool overwritten = composedKey
                ? await _util.SetIfNotExists("test:metadata", key, replacement, typeInfo, cancellationToken: cancellationToken)
                : await _util.SetIfNotExists(redisKey, replacement, typeInfo, cancellationToken: cancellationToken);
            overwritten.Should().BeFalse();

            var original = await _util.Get(redisKey, typeInfo, cancellationToken);
            original.Should().NotBeNull();
            original!.Id.Should().Be(doc.Id);

            if (composedKey)
                await _util.Set("test:metadata", key, replacement, typeInfo, cancellationToken: cancellationToken);
            else
                await _util.Set(redisKey, replacement, typeInfo, cancellationToken: cancellationToken);

            string? storedJson = await _util.GetString(redisKey, cancellationToken);
            storedJson.Should().Be(JsonSerializer.Serialize(replacement, typeInfo));

            var result = composedKey
                ? await _util.Get("test:metadata", key, typeInfo, cancellationToken)
                : await _util.Get(redisKey, typeInfo, cancellationToken);
            result.Should().NotBeNull();
            result!.Id.Should().Be(replacement.Id);
            result.CreatedAt.Should().Be(replacement.CreatedAt);

            await _util.SetHash(hashKey, "document", JsonSerializer.Serialize(doc, typeInfo), cancellationToken: cancellationToken);
            var hashResult = await _util.GetHash(hashKey, "document", typeInfo, cancellationToken);
            hashResult.Should().NotBeNull();
            hashResult!.Id.Should().Be(doc.Id);
            hashResult.CreatedAt.Should().Be(doc.CreatedAt);
        }
        finally
        {
            await _util.Remove(redisKey, cancellationToken: CancellationToken.None);
            await _util.Remove(hashKey, cancellationToken: CancellationToken.None);
        }
    }

    [Test]
    public async ValueTask Removed_cache_item_should_not_exist(CancellationToken cancellationToken)
    {
        string key = Faker.Random.AlphaNumeric(20);
        string? value = Faker.Random.AlphaNumeric(20);

        await _util.Set("test", key, value, cancellationToken: cancellationToken);

        await _util.Remove("test", key, cancellationToken: cancellationToken);

        string? rtnValue = await _util.GetString("test", key, cancellationToken);
        rtnValue.Should().BeNull();
    }

    [Test]
    public async ValueTask RemoveIfEqual_should_remove_matching_value(CancellationToken cancellationToken)
    {
        string key = Faker.Random.AlphaNumeric(20);
        string value = Faker.Random.AlphaNumeric(20);

        await _util.Set("test", key, value, cancellationToken: cancellationToken);

        bool removed = await _util.RemoveIfEqual("test", key, value, cancellationToken);
        string? result = await _util.GetString("test", key, cancellationToken);

        removed.Should().BeTrue();
        result.Should().BeNull();
    }

    [Test]
    public async ValueTask RemoveIfEqual_should_preserve_nonmatching_value(CancellationToken cancellationToken)
    {
        string key = Faker.Random.AlphaNumeric(20);
        string value = Faker.Random.AlphaNumeric(20);

        await _util.Set("test", key, value, cancellationToken: cancellationToken);

        bool removed = await _util.RemoveIfEqual("test", key, "different", cancellationToken);
        string? result = await _util.GetString("test", key, cancellationToken);

        removed.Should().BeFalse();
        result.Should().Be(value);

        await _util.Remove("test", key, cancellationToken: cancellationToken);
    }

    [Test]
    public async ValueTask ExpireIfEqual_should_renew_matching_value(CancellationToken cancellationToken)
    {
        string key = Faker.Random.AlphaNumeric(20);
        string value = Faker.Random.AlphaNumeric(20);

        await _util.Set("test", key, value, System.TimeSpan.FromSeconds(10), cancellationToken: cancellationToken);

        bool renewed = await _util.ExpireIfEqual("test", key, value, System.TimeSpan.FromMinutes(1), cancellationToken);
        System.TimeSpan? ttl = await _util.GetTimeToLive("test", key, cancellationToken);

        renewed.Should().BeTrue();
        ttl.Should().BeGreaterThan(System.TimeSpan.FromSeconds(50));

        await _util.Remove("test", key, cancellationToken: cancellationToken);
    }

    [Test]
    public async ValueTask ExpireIfEqual_should_preserve_ttl_for_nonmatching_value(CancellationToken cancellationToken)
    {
        string key = Faker.Random.AlphaNumeric(20);
        string value = Faker.Random.AlphaNumeric(20);

        await _util.Set("test", key, value, System.TimeSpan.FromSeconds(10), cancellationToken: cancellationToken);

        bool renewed = await _util.ExpireIfEqual("test", key, "different", System.TimeSpan.FromMinutes(1), cancellationToken);
        System.TimeSpan? ttl = await _util.GetTimeToLive("test", key, cancellationToken);

        renewed.Should().BeFalse();
        ttl.Should().BeLessThan(System.TimeSpan.FromSeconds(15));

        await _util.Remove("test", key, cancellationToken: cancellationToken);
    }

    [Test]
    public async ValueTask List_operations_should_preserve_order(CancellationToken cancellationToken)
    {
        string key = $"test:list:{Faker.Random.AlphaNumeric(20)}";
        await _util.PushListRight(key, "first", cancellationToken: cancellationToken);
        await _util.PushListRight(key, "second", cancellationToken: cancellationToken);

        (await _util.GetListLength(key, cancellationToken: cancellationToken)).Should().Be(2);
        (await _util.GetListValue(key, 0, cancellationToken: cancellationToken)).Should().Be("first");
        (await _util.PopListLeft(key, cancellationToken: cancellationToken)).Should().Be("first");
        (await _util.PopListLeft(key, cancellationToken: cancellationToken)).Should().Be("second");

        await _util.Remove(key, cancellationToken: cancellationToken);
    }

    [Test]
    public async ValueTask Set_and_sorted_set_operations_should_round_trip(CancellationToken cancellationToken)
    {
        string setKey = $"test:set:{Faker.Random.AlphaNumeric(20)}";
        string sortedSetKey = $"test:sorted:{Faker.Random.AlphaNumeric(20)}";

        (await _util.AddSetValue(setKey, "member", cancellationToken: cancellationToken)).Should().BeTrue();
        (await _util.GetSetValues(setKey, cancellationToken: cancellationToken)).Should().Contain("member");
        (await _util.RemoveSetValue(setKey, "member", cancellationToken: cancellationToken)).Should().BeTrue();

        (await _util.AddSortedSetValue(sortedSetKey, "later", 2, cancellationToken: cancellationToken)).Should().BeTrue();
        (await _util.AddSortedSetValue(sortedSetKey, "first", 1, cancellationToken: cancellationToken)).Should().BeTrue();
        (await _util.GetSortedSetScore(sortedSetKey, "later", cancellationToken: cancellationToken)).Should().Be(2);
        (await _util.GetSortedSetValuesByScore(sortedSetKey, maximumScore: 2, cancellationToken: cancellationToken)).Should().ContainInOrder("first", "later");

        await _util.Remove(setKey, cancellationToken: cancellationToken);
        await _util.Remove(sortedSetKey, cancellationToken: cancellationToken);
    }

    [Test]
    public async ValueTask Transaction_should_apply_operations_when_condition_matches(CancellationToken cancellationToken)
    {
        string sourceKey = $"test:transaction-source:{Faker.Random.AlphaNumeric(20)}";
        string destinationKey = $"test:transaction-destination:{Faker.Random.AlphaNumeric(20)}";
        await _util.PushListRight(sourceKey, "work-item", cancellationToken: cancellationToken);

        bool executed = await _util.ExecuteTransaction(transaction =>
        {
            transaction.AddCondition(Condition.ListIndexEqual(sourceKey, 0, "work-item"));
            _ = transaction.ListLeftPopAsync(sourceKey);
            _ = transaction.ListRightPushAsync(destinationKey, "work-item");
        }, cancellationToken);

        executed.Should().BeTrue();
        (await _util.GetListLength(sourceKey, cancellationToken: cancellationToken)).Should().Be(0);
        (await _util.GetListValue(destinationKey, 0, cancellationToken: cancellationToken)).Should().Be("work-item");

        await _util.Remove(sourceKey, cancellationToken: cancellationToken);
        await _util.Remove(destinationKey, cancellationToken: cancellationToken);
    }

    [Test]
    public void BuildKey_should_produce_expected()
    {
        string? key = Faker.Random.AlphaNumeric(25);

        string result = RedisUtil.BuildKey("test", key);

        result.Should().Be($"test:{key}");
    }

    [Test]
    public void BuildKey_with_malicious_key_should_produce_expected()
    {
        const string key = " ; ' test";
        string result = RedisUtil.BuildKey("test", key);

        string? escaped = key.ToEscaped();

        result.Should().Be($"test:{escaped}");
    }

    [Test]
    public void BuildKey_with_two_keys_should_produce_expected()
    {
        string result = RedisUtil.BuildKey("test", "one", "two");

        result.Should().Be("test:one:two");
    }

    [Test]
    public void BuildKey_with_three_keys_should_escape_and_skip_null_keys()
    {
        const string key = " ; ' test";
        string result = RedisUtil.BuildKey("test", "one", null, key);

        result.Should().Be($"test:one:{key.ToEscaped()}");
    }

}

