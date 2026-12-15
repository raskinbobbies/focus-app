using FocusApp.Browser;
using Xunit;

namespace Focus.Tests;

public class MoveJoinTests
{
    /// Each step does its work, unless it is listed in Before (throws first) or Nothing (does nothing). One in
    /// After throws once done. A question in Before can't be answered.
    sealed class Fake : IMoveJoin
    {
        public readonly HashSet<string> Before = [], After = [], Nothing = [];
        public readonly List<string> Done = [];
        public bool IsHeld, HasTab, IsHidden, HasView;

        void Step(string name, Action work)
        {
            if (Before.Contains(name)) throw new InvalidOperationException(name);
            if (!Nothing.Contains(name)) { work(); Done.Add(name); }
            if (After.Contains(name)) throw new InvalidOperationException(name);
        }

        bool Ask(string name, bool value) => Before.Contains(name) ? throw new InvalidOperationException(name) : value;

        public void Attach() => Step("attach", () => IsHeld = true);
        public void AddTab() => Step("add tab", () => HasView = HasTab = true);
        public void Hide() => Step("hide", () => IsHidden = true);
        public void GiveBack() => Step("give back", () => IsHeld = IsHidden = false);
        public void RemoveTab() => Step("remove tab", () => { Assert.False(IsHeld); HasTab = false; });
        public void DropView() => Step("drop view", () => { if (!HasTab) HasView = false; });
        public bool Held => Ask("held", IsHeld);
        public bool InView => Ask("in view", HasTab); // GiveBack leaves the tab
        public bool Hidden => Ask("hidden", IsHeld && IsHidden);
    }

    readonly Fake _join = new();

    MoveError Run()
    {
        var result = MoveJoin.Run(_join, (_, _) => { });
        // Whatever threw: success has all three, a failure leaves nothing, and a held window keeps its tab.
        if (result == MoveError.None) Assert.True(_join.IsHeld && _join.HasTab && _join.IsHidden);
        if (result == MoveError.JoinFailed) Assert.False(_join.IsHeld || _join.HasTab);
        if (_join.IsHeld) Assert.DoesNotContain("remove tab", _join.Done);
        return result;
    }

    [Fact]
    public void Joins()
    {
        Assert.Equal(MoveError.None, Run());
        Assert.Equal(["attach", "add tab", "hide"], _join.Done); // no view is dropped after a success
    }

    [Fact]
    public void A_refused_window_is_left_alone()
    {
        _join.Nothing.Add("attach");
        Assert.Equal(MoveError.JoinFailed, Run());
        Assert.Equal(["drop view"], _join.Done);
    }

    [Theory]
    [InlineData("attach", false, MoveError.JoinFailed)]
    [InlineData("attach", true, MoveError.None)] // it may have a tab to add
    [InlineData("add tab", false, MoveError.JoinFailed)]
    [InlineData("add tab", true, MoveError.None)] // a handler threw once the tab was in: hidden all the same
    [InlineData("hide", false, MoveError.JoinFailed)]
    [InlineData("hide", true, MoveError.None)]
    public void Recovers_from_a_throw_before_or_after_each_step(string step, bool after, MoveError result)
    {
        (after ? _join.After : _join.Before).Add(step);
        Assert.Equal(result, Run());
        Assert.Equal(result == MoveError.None, _join.HasView);
    }

    [Fact]
    public void Gives_back_a_window_attached_with_no_tab_to_add()
    {
        _join.After.Add("attach");
        _join.Nothing.Add("add tab");
        Assert.Equal(MoveError.JoinFailed, Run());
        Assert.Equal(["attach", "give back", "drop view"], _join.Done);
    }

    [Fact]
    public void Gives_back_a_window_that_stays_shown_and_removes_its_tab()
    {
        _join.Nothing.Add("hide"); // no throw, but it is still visible
        Assert.Equal(MoveError.JoinFailed, Run());
        Assert.Equal(["attach", "add tab", "give back", "remove tab", "drop view"], _join.Done);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Keeps_the_tab_of_a_window_it_cannot_give_back(bool throws)
    {
        _join.Nothing.Add("hide");
        (throws ? _join.Before : _join.Nothing).Add("give back");
        Assert.Equal(MoveError.Unknown, Run());
        Assert.True(_join.HasTab && _join.HasView);
    }

    [Theory]
    [InlineData("give back", true, MoveError.JoinFailed)] // it was given back all the same
    [InlineData("remove tab", false, MoveError.Unknown)]
    [InlineData("remove tab", true, MoveError.JoinFailed)]
    [InlineData("drop view", false, MoveError.JoinFailed)]
    [InlineData("drop view", true, MoveError.JoinFailed)]
    public void Survives_a_throw_in_the_clean_up(string step, bool after, MoveError result)
    {
        _join.Nothing.Add("hide");
        (after ? _join.After : _join.Before).Add(step);
        Assert.Equal(result, Run());
    }

    [Theory]
    [InlineData("held")]
    [InlineData("in view")]
    [InlineData("hidden")]
    public void Never_succeeds_on_a_question_it_cannot_answer(string question)
    {
        _join.Before.Add(question);
        Assert.NotEqual(MoveError.None, Run());
    }
}
