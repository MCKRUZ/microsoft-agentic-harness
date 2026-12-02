using Application.Core.Validation;
using Domain.Common.Config.AI.SkillEvidence;
using FluentAssertions;
using Xunit;

namespace Application.Core.Tests.Validation;

public sealed class SkillEvidenceConfigValidatorTests
{
    private readonly SkillEvidenceConfigValidator _sut = new();

    [Fact]
    public void Validate_Defaults_Passes()
    {
        var result = _sut.Validate(new SkillEvidenceConfig());

        result.IsValid.Should().BeTrue();
    }

    [Fact]
    public void Defaults_RecordNothing()
    {
        var config = new SkillEvidenceConfig();

        config.Enabled.Should().BeFalse();
        config.ContributingTenants.Should().BeEmpty();
        config.IncludeUntenantedTurns.Should().BeFalse();
    }

    [Theory]
    [InlineData("graph")]
    [InlineData("in_memory")]
    public void Validate_KnownStoreProvider_Passes(string provider)
    {
        var result = _sut.Validate(new SkillEvidenceConfig { StoreProvider = provider });

        result.IsValid.Should().BeTrue();
    }

    [Theory]
    [InlineData("")]
    [InlineData("Graph")]
    [InlineData("neo4j")]
    public void Validate_UnknownStoreProvider_Fails(string provider)
    {
        var result = _sut.Validate(new SkillEvidenceConfig { StoreProvider = provider });

        result.Errors.Should().Contain(e => e.PropertyName == nameof(SkillEvidenceConfig.StoreProvider));
    }

    [Theory]
    [InlineData(1)]
    [InlineData(SkillEvidenceConfigValidator.MaxTaskGistChars)]
    public void Validate_GistCapAtBoundary_Passes(int maxChars)
    {
        var result = _sut.Validate(new SkillEvidenceConfig { TaskGistMaxChars = maxChars });

        result.IsValid.Should().BeTrue();
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    [InlineData(SkillEvidenceConfigValidator.MaxTaskGistChars + 1)]
    public void Validate_GistCapOutOfRange_Fails(int maxChars)
    {
        var result = _sut.Validate(new SkillEvidenceConfig { TaskGistMaxChars = maxChars });

        result.Errors.Should().Contain(e => e.PropertyName == nameof(SkillEvidenceConfig.TaskGistMaxChars));
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    public void Validate_BlankContributingTenant_Fails(string tenant)
    {
        var result = _sut.Validate(new SkillEvidenceConfig { ContributingTenants = ["tenant-a", tenant] });

        result.Errors.Should().Contain(e => e.PropertyName.StartsWith(nameof(SkillEvidenceConfig.ContributingTenants)));
    }

    [Fact]
    public void Validate_NullContributingTenants_Fails()
    {
        var result = _sut.Validate(new SkillEvidenceConfig { ContributingTenants = null! });

        result.Errors.Should().Contain(e => e.PropertyName == nameof(SkillEvidenceConfig.ContributingTenants));
    }
}
