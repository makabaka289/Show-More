using CardReminder.Scripts;
using Xunit;

namespace CardReminder.UnitTests;

public sealed class ManualMarkMotionTests
{
    [Fact]
    public void LockRestartsOnRetargetButDoesNotReplayOnRelease()
    {
        var motion = new ManualMarkMotion();
        Assert.Equal(1f, motion.EnemyLock(0));
        motion.LockEnemy(0);
        Assert.Equal(.5f, motion.EnemyLock(180));
        motion.LockEnemy(200);
        motion.Present(380, received: false, sent: 1, target: true, second: false);
        Assert.Equal(.5f, motion.EnemyLock(380));
        Assert.Equal(1f, motion.EnemyLock(560));
        Assert.Equal(0f, motion.Sweep(380));
        Assert.Equal(.5f, motion.Sweep(610));
        Assert.Equal(1f, motion.Sweep(840));
    }

    [Theory]
    [InlineData(false, -1, true, false, false)]
    [InlineData(false, 0, false, true, false)]
    [InlineData(false, 1, false, false, false)]
    [InlineData(false, 2, false, true, true)]
    [InlineData(true, 0, true, false, true)]
    [InlineData(true, 0, false, true, true)]
    [InlineData(true, 0, false, false, false)]
    public void OnlySharedConnectionsSweep(bool received, int sent, bool target, bool second, bool expected)
    {
        var motion = new ManualMarkMotion();
        motion.Present(100, received, sent, target, second);
        Assert.Equal(expected, motion.Sweep(101) < 1);
        Assert.Equal(received && target, motion.EnemyLock(101) < 1);
    }

    [Fact]
    public void OnlyLocalFollowUpPulsesAndANewMarkInterruptsIt()
    {
        var motion = new ManualMarkMotion();
        motion.Present(10, received: true, sent: 0, target: false, second: true);
        Assert.Equal(1f, motion.Handoff(15));
        motion.Advance(100, mine: false);
        Assert.Equal(1f, motion.Sweep(100));
        Assert.Equal(1f, motion.Handoff(100));
        Assert.Equal(1f, motion.Badge(100, 2));
        motion.Advance(120, mine: true);
        Assert.Equal(1f, motion.Badge(120, 1));
        Assert.Equal(.5f, motion.Badge(410, 2));
        Assert.Equal(1f, motion.Badge(700, 2));
        Assert.Equal(.5f, motion.Handoff(670));
        Assert.Equal(1f, motion.Handoff(1220));
        motion.Advance(1300, mine: true);
        motion.Present(1360, received: true, sent: 0, target: true, second: false);
        Assert.Equal(1f, motion.Handoff(1360));
        Assert.Equal(1f, motion.Badge(1360, 2));
        Assert.Equal(0f, motion.Badge(1360, 1));
        motion.Pick(1400, 2);
        Assert.Equal(1f, motion.EnemyLock(1400));
        Assert.Equal(1f, motion.Sweep(1400));
    }
}
