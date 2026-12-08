using Exvs2.CardServer.Core.Game;
using Exvs2.CardServer.Http;
using Exvs2.CardServer.Protocol.Game;
using Microsoft.Extensions.Logging;
using Xunit;

namespace Exvs2.CardServer.Tests;

/// <summary>EXV-4: stub answers must reach the card-server log so a cab test shows whether the game sends them.</summary>
public class GameEndpointLogLevelTests
{
    [Theory]
    [InlineData(MethodType.MthdSaveBattleLogOn)]
    [InlineData(MethodType.MthdSaveBattleLog)]
    [InlineData(MethodType.MthdSaveMedal)]
    public void Stub_answers_are_logged_at_information(MethodType type)
    {
        Assert.Equal(Coverage.Stub, GameService.Table[type]);
        Assert.Equal(LogLevel.Information, GameEndpoint.LevelFor(type, Error.Success, Coverage.Stub));
    }

    [Theory]
    [InlineData(MethodType.MthdPing)]
    [InlineData(MethodType.MthdLoadRanking)]
    [InlineData(MethodType.MthdCheckResourceData)]
    public void Frequent_polls_stay_at_debug(MethodType type) =>
        Assert.Equal(LogLevel.Debug, GameEndpoint.LevelFor(type, Error.Success, GameService.Table[type]));

    [Fact]
    public void Implemented_success_is_information_and_errors_are_warnings()
    {
        Assert.Equal(LogLevel.Information, GameEndpoint.LevelFor(MethodType.MthdSaveVsmOnResult, Error.Success, Coverage.Implemented));
        Assert.Equal(LogLevel.Information, GameEndpoint.LevelFor(MethodType.MthdSaveUserPlayResearchData, Error.Success, GameService.Table[MethodType.MthdSaveUserPlayResearchData]));
        Assert.Equal(LogLevel.Warning, GameEndpoint.LevelFor(MethodType.MthdSaveBattleLogOn, Error.ErrServer, Coverage.Stub));
        Assert.Equal(LogLevel.Warning, GameEndpoint.LevelFor(MethodType.MthdPing, Error.ErrRequest, Coverage.Implemented));
    }
}
