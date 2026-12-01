using SmartCon.Revit.Agent.Query;
using Xunit;

namespace SmartCon.Tests.Agent.Tools;

/// <summary>
/// Модульные тесты приоритетного выбора имени параметра раздела вида в <see cref="AgentViewSection"/>.
/// </summary>
public sealed class AgentViewSectionTests
{
    [Fact]
    public void CandidatePriority_MatchesExpectedOrder()
    {
        var primary = AgentViewSection.GetCandidatePriority("Раздел");
        var projectSection = AgentViewSection.GetCandidatePriority("Раздел проекта");
        var englishSection = AgentViewSection.GetCandidatePriority("section");
        var prefixedStampSection = AgentViewSection.GetCandidatePriority("BIM_Штамп Раздел проекта");
        var unrelated = AgentViewSection.GetCandidatePriority("Комментарии");

        Assert.Equal(0, primary);
        Assert.True(primary < projectSection);
        Assert.True(projectSection < englishSection);
        Assert.True(englishSection < prefixedStampSection);
        Assert.Equal(-1, unrelated);
        Assert.Equal(-1, AgentViewSection.GetCandidatePriority(null));
    }

    [Fact]
    public void IsBetterCandidate_FilledFallbackBeatsEmptyPrimary_AndTiesBreakDeterministically()
    {
        // Заполненный фолбэк («Раздел проекта») важнее пустого основного («Раздел»).
        Assert.True(AgentViewSection.IsBetterCandidate(
            candidatePriority: 1,
            candidateName: "Раздел проекта",
            candidateHasValue: true,
            bestPriority: 0,
            bestName: "Раздел",
            bestHasValue: false));

        // При обоих заполненных более высокий приоритет («Раздел» = 0) выигрывает.
        Assert.False(AgentViewSection.IsBetterCandidate(
            candidatePriority: 1,
            candidateName: "Раздел проекта",
            candidateHasValue: true,
            bestPriority: 0,
            bestName: "Раздел",
            bestHasValue: true));

        // При равном приоритете 3 («*_Раздел проекта») побеждает более раннее по алфавиту имя.
        Assert.True(AgentViewSection.IsBetterCandidate(
            candidatePriority: 3,
            candidateName: "AR_Раздел проекта",
            candidateHasValue: true,
            bestPriority: 3,
            bestName: "ZR_Раздел проекта",
            bestHasValue: true));
    }
}
