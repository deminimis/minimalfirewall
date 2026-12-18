namespace MinimalFirewall;

internal static class IgnoreDurationOptions
{
    internal static readonly (string Label, TimeSpan Duration)[] Choices =
    [
        ("For 2 minutes", TimeSpan.FromMinutes(2)),
        ("For 10 minutes", TimeSpan.FromMinutes(10)),
        ("For 1 hour", TimeSpan.FromHours(1)),
        ("For 4 hours", TimeSpan.FromHours(4)),
        ("For 8 hours", TimeSpan.FromHours(8)),
        ("For 24 hours", TimeSpan.FromHours(24))
    ];
}
