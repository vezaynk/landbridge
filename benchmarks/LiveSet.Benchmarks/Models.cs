using System.Buffers.Binary;
using System.Security.Claims;
using LiveSet;
using Microsoft.AspNetCore.Components.Authorization;

namespace LiveSet.Benchmarks;

public enum WorkItemStatus
{
    Backlog = 0,
    Todo = 1,
    InProgress = 2,
    InReview = 3,
    Done = 4,
    Archived = 5,
}

/// <summary>
/// Realistic 8-field shared/public row model (Guid PK, integer sequence, FK ProjectId, selective BucketId,
/// heap-allocated Title &amp; Description strings, status enum, and timestamp).
/// </summary>
public sealed record PublicWorkItem(
    Guid Id,
    int SequenceNumber,
    Guid ProjectId,
    int BucketId,
    string Title,
    string Description,
    WorkItemStatus Status,
    DateTimeOffset UpdatedAt)
{
    public static IComparer<PublicWorkItem> Order { get; } =
        LiveOrder.By((PublicWorkItem r) => r.Status).ThenByDescending(r => r.UpdatedAt);
}

/// <summary>
/// Realistic 7-field per-user partitioned row model.
/// </summary>
public sealed record UserNotification(
    Guid Id,
    string UserId,
    Guid WorkItemId,
    string Title,
    bool IsRead,
    int Priority,
    DateTimeOffset CreatedAt)
{
    public static IComparer<UserNotification> Order { get; } =
        LiveOrder.By((UserNotification n) => n.IsRead).ThenByDescending(n => n.CreatedAt);
}

/// <summary>
/// Simulates Blazor Server's per-circuit <see cref="AuthenticationStateProvider"/>.
/// </summary>
public sealed class CircuitAuthenticationStateProvider : AuthenticationStateProvider
{
    private Task<AuthenticationState> _state = Task.FromResult(
        new AuthenticationState(new ClaimsPrincipal(new ClaimsIdentity())));

    public void SetAuthenticatedUser(string userId)
    {
        var claims = new[]
        {
            new Claim(ClaimTypes.NameIdentifier, userId),
            new Claim(ClaimTypes.Name, userId),
        };
        var principal = new ClaimsPrincipal(new ClaimsIdentity(claims, authenticationType: "BlazorServerCircuit"));
        _state = Task.FromResult(new AuthenticationState(principal));
        NotifyAuthenticationStateChanged(_state);
    }

    public override Task<AuthenticationState> GetAuthenticationStateAsync() => _state;
}

public static class DatasetGenerator
{
    public const int TargetSelectiveRows = 50;

    public static int GetBucketCount(int rowCount) => Math.Max(1, rowCount / TargetSelectiveRows);

    public static PublicWorkItem[] CreatePublicRows(int count)
    {
        var bucketCount = GetBucketCount(count);
        var projectIds = new Guid[bucketCount];
        for (var b = 0; b < bucketCount; b++)
        {
            projectIds[b] = DeterministicGuid(0x5052_4F4A, b);
        }

        var baseTime = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
        var rows = new PublicWorkItem[count];
        for (var i = 0; i < count; i++)
        {
            var bucket = i % bucketCount;
            var ordinalInBucket = i / bucketCount;
            // 10% Archived within every bucket (decorrelated from BucketId even when bucketCount % 10 == 0),
            // so Status != Archived matches count - (count / 10) rows and every bucket has active rows.
            var status = (((ordinalInBucket + bucket) % 10) == 0)
                ? WorkItemStatus.Archived
                : (WorkItemStatus)(i % 5);

            rows[i] = new PublicWorkItem(
                Id: DeterministicGuid(0x574F_524B, i),
                SequenceNumber: i,
                ProjectId: projectIds[bucket],
                BucketId: bucket,
                Title: $"Work item #{i}: Implement subsystem workflow module {i % 256}",
                Description: $"Detailed acceptance criteria and operational runbook notes for work item {i} in bucket {bucket}.",
                Status: status,
                UpdatedAt: baseTime.AddSeconds(i));
        }

        return rows;
    }

    public static UserNotification[] CreateUserNotifications(string userId, int userIndex, int count)
    {
        var baseTime = new DateTimeOffset(2026, 2, 1, 0, 0, 0, TimeSpan.Zero);
        var rows = new UserNotification[count];
        var prefix = (userIndex + 1) * 1_000_000;
        for (var i = 0; i < count; i++)
        {
            rows[i] = new UserNotification(
                Id: DeterministicGuid(0x4E4F_5446, prefix + i),
                UserId: userId,
                WorkItemId: DeterministicGuid(0x574F_524B, i),
                Title: $"[{userId}] Assignment update #{i} on tracked work item",
                IsRead: (i % 3) == 0,
                Priority: (i % 4) + 1,
                CreatedAt: baseTime.AddMinutes(i));
        }

        return rows;
    }

    public static Guid DeterministicGuid(uint namespaceTag, int index)
    {
        var seed = ((ulong)namespaceTag << 32) | (uint)index;
        var lo = SplitMix64(seed + 0x9E37_79B9_7F4A_7C15UL);
        var hi = SplitMix64(lo + 0xBF58_476D_1CE4_E5B9UL);
        Span<byte> bytes = stackalloc byte[16];
        BinaryPrimitives.WriteUInt64LittleEndian(bytes[..8], lo);
        BinaryPrimitives.WriteUInt64LittleEndian(bytes[8..16], hi);
        return new Guid(bytes);
    }

    private static ulong SplitMix64(ulong z)
    {
        z = (z ^ (z >> 30)) * 0xBF58_476D_1CE4_E5B9UL;
        z = (z ^ (z >> 27)) * 0x94D0_49BB_1331_11EBUL;
        return z ^ (z >> 31);
    }
}
