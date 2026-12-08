using PaRuX.Contracts;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class ModelDiscoveryObservationTests
{
    private static readonly DateTime Now = new(2026, 12, 8, 12, 0, 0, DateTimeKind.Utc);

    [Fact]
    public void Refreshing_other_candidates_does_not_change_the_retained_rows_observation()
    {
        var row = new ModelDiscoveryCandidate { LastSeenUtc = Now.AddDays(-1) };
        var snapshot = new ModelDiscoveryCatalog { LastSuccessUtc = Now.AddMinutes(-1), Candidates = [row] };
        Assert.Equal(row.LastSeenUtc, ModelDiscoveryObservation.CandidateMetadataUtc(snapshot, row, Now));
    }

    [Fact]
    public void Observation_after_the_catalogue_timestamp_or_using_a_future_catalogue_is_rejected()
    {
        var row = new ModelDiscoveryCandidate { LastSeenUtc = Now };
        var snapshot = new ModelDiscoveryCatalog { LastSuccessUtc = Now.AddMinutes(-1), Candidates = [row] };
        Assert.Null(ModelDiscoveryObservation.CandidateMetadataUtc(snapshot, row, Now));
        snapshot.LastSuccessUtc = Now.AddMinutes(1);
        Assert.Null(ModelDiscoveryObservation.CandidateMetadataUtc(snapshot, row, Now));
    }

    [Fact]
    public void Missing_or_ambiguous_dates_are_rejected_instead_of_using_the_refresh_date()
    {
        var row = new ModelDiscoveryCandidate();
        var snapshot = new ModelDiscoveryCatalog { LastSuccessUtc = Now, Candidates = [row] };
        Assert.Null(ModelDiscoveryObservation.CandidateMetadataUtc(snapshot, row, Now));
        row.LastSeenUtc = DateTime.SpecifyKind(Now, DateTimeKind.Unspecified);
        Assert.Null(ModelDiscoveryObservation.CandidateMetadataUtc(snapshot, row, Now));
        row.LastSeenUtc = Now;
        Assert.Equal(Now, ModelDiscoveryObservation.CandidateMetadataUtc(snapshot, row, Now));
        Assert.Null(ModelDiscoveryObservation.CandidateMetadataUtc(null, row, Now));
    }
}
