using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Sudoku.Application;
using Sudoku.Application.Interfaces;
using Sudoku.Application.Models;
using Sudoku.Application.Services;
using Sudoku.Domain;
using Sudoku.Infrastructure;

namespace Sudoku.Tests;

// New puzzles are requested over the circuit, which the HTTP rate limiter never
// sees. These run on the container AddApplication builds, so an allowance that
// stops being wired in fails here too.
public class PuzzleAllowanceTests
{
    [Fact]
    public async Task NewAsync_BurstSpent_RefusesWithoutGenerating()
    {
        using var circuit = new Circuit();
        await circuit.GenerateAsync(10);

        await Assert.ThrowsAsync<PuzzleAllowanceExceededException>(() => circuit.Game.NewAsync(Difficulty.Medium));

        Assert.Equal(10, circuit.Generator.Calls);
    }

    [Fact]
    public async Task New_BurstSpentThroughNewAsync_SharesTheSameAllowance()
    {
        using var circuit = new Circuit();
        await circuit.GenerateAsync(10);

        Assert.Throws<PuzzleAllowanceExceededException>(() => circuit.Game.New(Difficulty.Medium));

        Assert.Equal(10, circuit.Generator.Calls);
    }

    [Fact]
    public async Task NewAsync_AfterTheBurst_EarnsOnePuzzleEveryTwoSeconds()
    {
        using var circuit = new Circuit();
        await circuit.GenerateAsync(10);

        circuit.Clock.Advance(TimeSpan.FromSeconds(1.9));
        await Assert.ThrowsAsync<PuzzleAllowanceExceededException>(() => circuit.Game.NewAsync(Difficulty.Easy));
        circuit.Clock.Advance(TimeSpan.FromSeconds(0.1));
        await circuit.Game.NewAsync(Difficulty.Easy);
        await Assert.ThrowsAsync<PuzzleAllowanceExceededException>(() => circuit.Game.NewAsync(Difficulty.Easy));

        Assert.Equal(11, circuit.Generator.Calls);
    }

    [Fact]
    public async Task NewAsync_AfterALongIdle_NeverSavesUpMoreThanTheBurst()
    {
        using var circuit = new Circuit();
        await circuit.GenerateAsync(1); // the allowance starts counting here
        circuit.Clock.Advance(TimeSpan.FromHours(3));
        await circuit.GenerateAsync(10);

        await Assert.ThrowsAsync<PuzzleAllowanceExceededException>(() => circuit.Game.NewAsync(Difficulty.Easy));

        Assert.Equal(11, circuit.Generator.Calls);
    }

    [Fact]
    public async Task StartNewAsync_Refused_SaysSoAndLeavesTheCurrentGameIntact()
    {
        using var circuit = new Circuit();
        await circuit.StartAsync(10);
        circuit.Game.Select(0, 0);
        circuit.Game.Place(5);
        var board = circuit.Game.Current;
        var version = circuit.Session.BoardVersion;

        await circuit.Session.StartNewAsync(Difficulty.Hard);

        Assert.Equal("That's a lot of new puzzles at once - wait a moment, then try again.", circuit.Session.Message);
        Assert.Same(board, circuit.Game.Current);
        Assert.Equal(5, circuit.Game.Current.Get(0, 0));
        Assert.True(circuit.Game.CanUndo);
        Assert.Equal(version, circuit.Session.BoardVersion);
        Assert.Equal(Difficulty.Easy, circuit.Session.CurrentDifficulty);
        Assert.False(circuit.Session.IsGenerating);
    }

    [Fact]
    public async Task StartNewAsync_RefusedAfterAWin_KeepsTheWin()
    {
        using var circuit = new Circuit();
        await circuit.StartAsync(10);
        circuit.Session.MarkSolved();

        await circuit.Session.StartNewAsync(Difficulty.Hard);

        Assert.True(circuit.Session.IsSolved);
        Assert.Equal("That's a lot of new puzzles at once - wait a moment, then try again.", circuit.Session.Message);
    }

    [Fact]
    public void Host_PuzzleAllowanceSettings_ReachTheGame()
    {
        using var factory = new WebApplicationFactory<Program>().WithWebHostBuilder(b =>
        {
            b.UseSetting("PuzzleAllowance:Burst", "1");
            b.UseSetting("PuzzleAllowance:RefillInterval", "01:00:00");
        });
        using var scope = factory.Services.CreateScope();
        var game = scope.ServiceProvider.GetRequiredService<IGameService>();

        game.New(Difficulty.Easy);

        Assert.Throws<PuzzleAllowanceExceededException>(() => game.New(Difficulty.Easy));
    }

    [Fact]
    public void Options_ValuesThatWouldRemoveTheLimit_AreRejected()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => new PuzzleAllowanceOptions { Burst = 0 });
        Assert.Throws<ArgumentOutOfRangeException>(() => new PuzzleAllowanceOptions { Burst = 1001 });
        Assert.Throws<ArgumentOutOfRangeException>(() => new PuzzleAllowanceOptions { RefillInterval = TimeSpan.Zero });
        Assert.Throws<ArgumentOutOfRangeException>(() => new PuzzleAllowanceOptions { RefillInterval = TimeSpan.FromHours(2) });
    }

    // ----- fixtures ------------------------------------------------------

    // One player's scope, with only the generator and the leaves replaced.
    private sealed class Circuit : IDisposable
    {
        private readonly ServiceProvider _provider;
        private readonly IServiceScope _scope;

        public Circuit()
        {
            var services = new ServiceCollection();
            services.AddApplication();
            services.AddInfrastructure();
            services.AddSingleton<ISudokuGenerator>(Generator);
            services.AddScoped<IGameStore, MemoryGameStore>();
            services.AddSingleton<TimeProvider>(Clock);
            _provider = services.BuildServiceProvider();
            _scope = _provider.CreateScope();
        }

        public TestClock Clock { get; } = new();
        public CountingGenerator Generator { get; } = new();
        public IGameService Game => _scope.ServiceProvider.GetRequiredService<IGameService>();
        public GameSession Session => _scope.ServiceProvider.GetRequiredService<GameSession>();

        public async Task GenerateAsync(int puzzles)
        {
            for (var i = 0; i < puzzles; i++) await Game.NewAsync(Difficulty.Easy);
        }

        public async Task StartAsync(int puzzles)
        {
            for (var i = 0; i < puzzles; i++) await Session.StartNewAsync(Difficulty.Easy);
        }

        public void Dispose()
        {
            _scope.Dispose();
            _provider.Dispose();
        }
    }

    private sealed class CountingGenerator : ISudokuGenerator
    {
        public int Calls { get; private set; }

        public Board Generate(Difficulty difficulty)
        {
            Calls++;
            return TestBoards.Puzzle();
        }
    }
}
