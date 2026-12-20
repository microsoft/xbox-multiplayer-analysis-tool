// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.
// SPDX-License-Identifier: MIT

using System.Collections.Specialized;
using System.ComponentModel;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Runtime.ExceptionServices;
using System.Text;
using XMAT.DataAbstractionLayer;
using XMAT.SharedInterfaces;
using XMAT.WebServiceCapture;
using XMAT.WebServiceCapture.Models;
using XMAT.WebServiceCapture.Proxy;
using static XMAT.Tests.Proxy.ResponseStreamingTests;

namespace XMAT.Tests.Proxy
{
    [Collection(IsolatedProxyTests.Name)]
    public class AutoResponderTests
    {
        [Fact]
        public void Matcher_MatchesWithoutAResponseDefinition()
        {
            var matcher = new AutoResponderMatcher("https://*.example.test/Case/*", "POST");

            Assert.True(matcher.Matches("post", new Uri("https://api.example.test/Case/item")));
            Assert.False(matcher.Matches("GET", new Uri("https://api.example.test/Case/item")));
            Assert.False(matcher.Matches("POST", new Uri("https://api.example.test/case/item")));
            Assert.False(matcher.Matches("POST", new Uri("https://unrelated.test/Case/item")));
        }

        [Theory]
        [InlineData(null, "GET", "pattern")]
        [InlineData("", "GET", "pattern")]
        [InlineData("file:///example.test/path", "GET", "pattern")]
        [InlineData("ftp://example.test/path", "GET", "pattern")]
        [InlineData("https://example.test/\r\nInjected", "GET", "pattern")]
        [InlineData("https://example.test/", null, "method")]
        [InlineData("https://example.test/", "", "method")]
        [InlineData("https://example.test/", "GET POST", "method")]
        public void Matcher_ValidatesWithoutAResponseDefinition(string pattern, string method, string parameter)
        {
            var error = Assert.Throws<ArgumentException>(() => new AutoResponderMatcher(pattern, method));
            Assert.Equal(parameter, error.ParamName);
        }

        [Fact]
        public void Matcher_RejectsOverlongPatternsBeforeCompiling()
        {
            var error = Assert.Throws<ArgumentException>(() =>
                new AutoResponderMatcher("https://example.test/" + new string('a', 2048), "GET"));
            Assert.Equal("pattern", error.ParamName);
        }

        [Fact]
        public void Rules_MatchMethodAndAbsoluteUrlInOrder()
        {
            var rules = new AutoResponderRules();
            rules.Add(new AutoResponderRule("https://example.com/api/*", "POST", 429, "Retry-After: 3", "slow down", 0));
            rules.Add(new AutoResponderRule("https://example.com/*", "*", 503, "", "offline", 0));

            Assert.Equal(429, rules.Match("POST", new Uri("https://example.com/api/item?x=1")).Status);
            Assert.Equal(503, rules.Match("GET", new Uri("https://example.com/api/item")).Status);
            Assert.Null(rules.Match("POST", new Uri("https://another.example/api/item")));
            rules.Remove(rules.Items[0]);
            Assert.Equal(503, rules.Match("POST", new Uri("https://example.com/api/item")).Status);
        }

        // Every change is published before anyone hears of it: listeners of Items already match with the changed rules.
        [Fact]
        public void Rules_PublishChangesForAddReplaceRemoveAndImport()
        {
            var rules = new AutoResponderRules();
            var first = new AutoResponderRule("https://example.com/*", "*", 429, "", "", 0);
            var second = new AutoResponderRule("https://example.com/*", "*", 503, "", "", 0);
            var replacement = new AutoResponderRule("https://example.com/*", "*", 401, "", "", 0, id: first.Id);
            var imported = new AutoResponderRules();
            var importedRule = new AutoResponderRule("https://example.com/*", "*", 204, "", "", 0);
            var url = new Uri("https://example.com/");
            AutoResponderRule published = null;
            int heard = 0;
            ((INotifyPropertyChanged)rules.Items).PropertyChanged += (_, _) =>
                Assert.Same(published, rules.Match("GET", url));
            ((INotifyCollectionChanged)rules.Items).CollectionChanged += (_, _) =>
            {
                heard++;
                Assert.Same(published, rules.Match("GET", url));
            };

            published = first;
            rules.Add(first);
            rules.Add(second);
            Assert.Same(first, rules.Match("GET", new Uri("https://example.com/")));

            published = replacement;
            rules.Replace(first, replacement);
            Assert.Same(replacement, rules.Match("GET", new Uri("https://example.com/")));
            Assert.Equal(first.Id, replacement.Id);

            published = second;
            rules.Remove(replacement);
            Assert.Same(second, rules.Match("GET", new Uri("https://example.com/")));

            imported.Add(importedRule);
            AutoResponderRuleSet staged = rules.StageImport(imported.Export());
            published = staged.Rules[0];
            rules.ApplyImport(staged);
            AutoResponderRule restored = Assert.Single(rules.Items);
            Assert.Same(published, restored);
            Assert.Equal(importedRule.Status, restored.Status);
            Assert.Same(restored, rules.Match("GET", url));

            published = null;
            rules.Import(new AutoResponderRules().Export());
            Assert.Null(rules.Match("GET", url));
            Assert.Equal(6, heard);
        }

        [Fact]
        public void Rules_RejectDuplicateIdsWithoutChangingThePublishedList()
        {
            var rules = new AutoResponderRules();
            var first = new AutoResponderRule("https://example.test/one", "GET", 200, "", "", 0);
            var duplicate = new AutoResponderRule("https://example.test/two", "GET", 200, "", "", 0, id: first.Id);
            rules.Add(first);

            Assert.Throws<ArgumentException>(() => rules.Add(duplicate));
            Assert.Same(first, Assert.Single(rules.Items));
            Assert.Same(first, rules.Match("GET", new Uri("https://example.test/one")));
        }

        [Fact]
        public void Rules_AddRangeAddsEveryRuleOrNone()
        {
            var rules = new AutoResponderRules();
            AutoResponderRule first = ExactRule("/first"), added = ExactRule("/added");
            rules.Add(first);

            // An ID repeated in the batch, or one that a rule here already has, adds none of the batch.
            Assert.Throws<ArgumentException>(() => rules.AddRange(new[] { added, ExactRule("/other", added.Id) }));
            Assert.Throws<ArgumentException>(() => rules.AddRange(new[] { added, ExactRule("/other", first.Id) }));
            Assert.Same(first, Assert.Single(rules.Items));
            Assert.Null(rules.Match("GET", ExampleUrl("/added")));

            // So does a batch that would pass 128 rules.
            rules.AddRange(Enumerable.Range(0, 126).Select(index => ExactRule($"/{index}")).ToArray());
            Assert.Throws<ArgumentException>(() => rules.AddRange(new[] { added, ExactRule("/other") }));
            Assert.Equal(127, rules.Items.Count);
            Assert.Null(rules.Match("GET", ExampleUrl("/added")));

            rules.AddRange(new[] { added });
            Assert.Equal(128, rules.Items.Count);
            Assert.Same(added, rules.Match("GET", ExampleUrl("/added")));
        }

        // The same IDs, and one new rule for each rule given (Space and the check box).
        [Fact]
        public void Rules_SetEnabledReplacesTheGivenRulesInPlace()
        {
            var rules = new AutoResponderRules();
            AutoResponderRule a = ExactRule("/a"), b = ExactRule("/b"), c = ExactRule("/c");
            rules.AddRange(new[] { a, b, c });
            int changes = 0;
            rules.PropertyChanged += (_, args) =>
            {
                if (args.PropertyName == nameof(AutoResponderRules.ActiveRuleCount)) changes++;
            };

            IReadOnlyList<AutoResponderRule> off = rules.SetEnabled(new[] { c, a, c }, false);

            Assert.Equal(new[] { c.Id, a.Id, c.Id }, off.Select(rule => rule.Id));
            Assert.Same(off[0], off[2]);
            Assert.All(off, rule => Assert.False(rule.Enabled));
            Assert.Equal(new[] { off[1], b, off[0] }, rules.Items);
            Assert.Null(rules.Match("GET", ExampleUrl("/a")));
            Assert.Same(b, rules.Match("GET", ExampleUrl("/b")));
            Assert.Equal(1, rules.ActiveRuleCount);
            Assert.Equal(1, changes);

            // A rule that was replaced no longer exists: nothing changes, not even the rules given before it.
            Assert.Throws<ArgumentException>(() => rules.SetEnabled(new[] { b, a }, false));
            Assert.Same(b, rules.Items[1]);

            // Rules that are already as asked come back as they are, and no change is published.
            Assert.Same(b, Assert.Single(rules.SetEnabled(new[] { b }, true)));
            Assert.Equal(1, changes);
            Assert.Equal(new[] { a.Id, c.Id }, rules.SetEnabled(new[] { off[1], off[0] }, true).Select(rule => rule.Id));
            Assert.Equal(3, rules.ActiveRuleCount);
            Assert.Equal(2, changes);
        }

        // Alt+Up and Alt+Down; a rule at either end holds back the selected rules next to it.
        [Fact]
        public void Rules_MoveShiftsTheGivenRulesTogether()
        {
            var rules = new AutoResponderRules();
            AutoResponderRule a = ExactRule("/a"), b = ExactRule("/b"), c = ExactRule("/c"), d = ExactRule("/d");
            rules.AddRange(new[] { a, b, c, d });

            Assert.True(rules.Move(new[] { d, c }, -1));
            Assert.Equal(new[] { a, c, d, b }, rules.Items);
            Assert.False(rules.Move(new[] { c, a }, -1));
            Assert.False(rules.Move(new[] { b }, 1));
            Assert.Equal(new[] { a, c, d, b }, rules.Items);
            Assert.True(rules.Move(new[] { a, d }, 1));
            Assert.Equal(new[] { c, a, b, d }, rules.Items);
            Assert.Equal(2, rules.Evaluate("GET", ExampleUrl("/a")).MatchedRuleIndex);
            Assert.Equal(4, rules.Evaluate("GET", ExampleUrl("/d")).MatchedRuleIndex);

            Assert.Throws<ArgumentException>(() => rules.Move(new[] { a, ExactRule("/a") }, 1));
            Assert.Throws<ArgumentOutOfRangeException>(() => rules.Move(new[] { a }, 2));
            Assert.Equal(new[] { c, a, b, d }, rules.Items);
        }

        [Fact]
        public void Rules_RemoveRangeRemovesTheRulesStillHereTogether()
        {
            var rules = new AutoResponderRules();
            AutoResponderRule a = ExactRule("/a"), b = ExactRule("/b"), c = ExactRule("/c");
            rules.AddRange(new[] { a, b, c });
            int changes = 0;
            rules.PropertyChanged += (_, args) =>
            {
                if (args.PropertyName == nameof(AutoResponderRules.ActiveRuleCount)) changes++;
            };

            rules.RemoveRange(new[] { ExactRule("/a"), c, a });

            Assert.Same(b, Assert.Single(rules.Items));
            Assert.Null(rules.Match("GET", ExampleUrl("/a")));
            Assert.Null(rules.Match("GET", ExampleUrl("/c")));
            Assert.Equal(1, changes);
            rules.RemoveRange(new[] { ExactRule("/b") });
            Assert.Equal(1, changes);

            // The list itself, which shrinks as the rules go.
            rules.RemoveRange(rules.Items);
            Assert.Empty(rules.Items);
            Assert.Null(rules.Match("GET", ExampleUrl("/b")));
        }

        // Listeners hear outside the lock, so another thread can read the rules; the list still shows the whole removal.
        [Fact]
        public void Rules_RemoveRangeCompletesAndNotifiesOutsideTheLockWhenAnObserverThrows()
        {
            var rules = new AutoResponderRules();
            AutoResponderRule a = ExactRule("/a"), b = ExactRule("/b");
            rules.AddRange(new[] { a, b });
            ((INotifyCollectionChanged)rules.Items).CollectionChanged += (_, _) =>
                throw new InvalidOperationException("Synthetic observer failure.");
            var heard = new List<bool>();
            rules.PropertyChanged += (_, args) =>
            {
                if (args.PropertyName == nameof(AutoResponderRules.ActiveRuleCount))
                    heard.Add(OnAnotherThread(() => rules.Enabled));
            };

            Assert.Throws<InvalidOperationException>(() => rules.RemoveRange(new[] { a, b }));

            Assert.Empty(rules.Items);
            Assert.Empty(rules.Published(out _).Rules);
            Assert.Null(rules.Match("GET", ExampleUrl("/a")));
            Assert.Null(rules.Match("GET", ExampleUrl("/b")));
            Assert.Equal(new[] { true }, heard);
        }

        // Load replaces the rules with AutoResponder off in one change, published first; they never apply until people turn
        // AutoResponder on, even when a listener turns it on, whether or not that listener then throws.
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void Rules_ApplyImportInactiveNeverPublishesTheLoadedRulesSwitchedOn(bool observerThrows)
        {
            var rules = new AutoResponderRules();
            rules.Add(new AutoResponderRule("https://example.test/*", "*", 503, "", "", 0));
            var source = new AutoResponderRules { LocalNotFound = true };
            source.Add(new AutoResponderRule("https://example.test/*", "*", 201, "", "", 0));
            AutoResponderRuleSet staged = rules.StageImport(source.Export());
            Uri url = ExampleUrl("/a");
            var seen = new List<int?>();
            ((INotifyCollectionChanged)rules.Items).CollectionChanged += (_, _) =>
            {
                seen.Add(OnAnotherThread(() => rules.Match("GET", url)?.Status));
                rules.Enabled = true;
                seen.Add(OnAnotherThread(() => rules.Match("GET", url)?.Status));
                if (observerThrows) throw new InvalidOperationException("Synthetic observer failure.");
            };
            var heard = new List<bool>();
            rules.PropertyChanged += (_, _) => heard.Add(OnAnotherThread(() => rules.LocalNotFound));

            if (observerThrows)
                Assert.Throws<InvalidOperationException>(() => rules.ApplyImportInactive(staged));
            else
                rules.ApplyImportInactive(staged);

            Assert.Equal(new int?[] { null, null }, seen);
            Assert.Equal(new[] { true, true, true }, heard);
            Assert.False(rules.Enabled);
            Assert.True(rules.LocalNotFound);
            Assert.Equal(201, Assert.Single(rules.Items).Status);
            Assert.Equal(rules.Items, rules.Published(out bool enabled).Rules);
            Assert.False(enabled);
            Assert.Null(rules.Match("GET", url));
            Assert.False(rules.Evaluate("GET", new Uri("https://other.test/")).LocalMiss);

            rules.Enabled = true;
            Assert.Equal(201, rules.Match("GET", url).Status);
            Assert.True(rules.Evaluate("GET", new Uri("https://other.test/")).LocalMiss);
        }

        [Fact]
        public void Rules_MatchRemainsCurrentWhenANotificationThrows()
        {
            var rules = new AutoResponderRules();
            var rule = new AutoResponderRule("https://example.test/*", "*", 429, "", "", 0);
            var url = new Uri("https://example.test/");
            rules.Add(rule);
            Assert.Same(rule, rules.Match("GET", url));
            ((INotifyCollectionChanged)rules.Items).CollectionChanged += (_, _) =>
                throw new InvalidOperationException("Synthetic observer failure.");

            Assert.Throws<InvalidOperationException>(() => rules.Remove(rule));

            Assert.Empty(rules.Items);
            Assert.Null(rules.Match("GET", url));
        }

        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public void Rules_MatchDoesNotAllocateARuleListPerRequest(bool enabled)
        {
            var rules = new AutoResponderRules { Enabled = enabled };
            for (int i = 0; i < 128; i++)
                rules.Add(new AutoResponderRule($"https://example.test/{i}", "POST", 200, "", "", 0));
            var url = new Uri("https://example.test/");
            Assert.Null(rules.Match("GET", url));

            long before = GC.GetAllocatedBytesForCurrentThread();
            int misses = 0;
            for (int i = 0; i < 2048; i++)
                if (rules.Match("GET", url) == null) misses++;
            long allocated = GC.GetAllocatedBytesForCurrentThread() - before;

            Assert.Equal(2048, misses);
            Assert.InRange(allocated, 0, 16384);
        }

        // A listener that adds rules while it hears of an addition is held to 128 rules, counting the rules it hears of.
        [Theory]
        [InlineData(126, true)]
        [InlineData(127, false)]
        public void Rules_ListenersThatAddRulesAreHeldTo128Rules(int count, bool fits)
        {
            var rules = new AutoResponderRules();
            AutoResponderRule a = ExactRule("/a"), b = ExactRule("/b");
            AutoResponderRule[] more = Enumerable.Range(0, count).Select(index => ExactRule($"/more/{index}")).ToArray();
            ArgumentException refused = null;
            bool adding = false;
            ((INotifyCollectionChanged)rules.Items).CollectionChanged += (_, _) =>
            {
                if (adding) return;
                adding = true;
                try { rules.AddRange(more); }
                catch (ArgumentException ex) { refused = ex; }
            };

            rules.AddRange(new[] { a, b });

            Assert.Equal(fits, refused == null);
            AutoResponderRule[] expected = fits ? new[] { a, b }.Concat(more).ToArray() : new[] { a, b };
            Assert.Equal(expected, rules.Items);
            Assert.Equal(expected, rules.Published(out _).Rules);
            Assert.Same(fits ? more[^1] : null, rules.Match("GET", ExampleUrl($"/more/{count - 1}")));
        }

        // Items shows the whole change, with one Reset for listeners that missed the failed step; rules' listeners hear.
        [Theory]
        [InlineData("add", NotifyCollectionChangedAction.Add)]
        [InlineData("toggle", NotifyCollectionChangedAction.Replace)]
        [InlineData("move", NotifyCollectionChangedAction.Move)]
        [InlineData("remove", NotifyCollectionChangedAction.Remove)]
        public void Rules_ApplyWholeChangesWhenAListenerThrows(string change, NotifyCollectionChangedAction step)
        {
            var rules = new AutoResponderRules();
            AutoResponderRule a = ExactRule("/a"), b = ExactRule("/b"), c = ExactRule("/c");
            if (change != "add") rules.AddRange(new[] { a, b, c });
            var actions = new List<NotifyCollectionChangedAction>();
            ((INotifyCollectionChanged)rules.Items).CollectionChanged += (_, args) =>
            {
                actions.Add(args.Action);
                throw new InvalidOperationException("Synthetic observer failure.");
            };
            int heard = 0;
            rules.PropertyChanged += (_, args) =>
            {
                if (args.PropertyName == nameof(AutoResponderRules.ActiveRuleCount)) heard++;
            };

            Assert.Throws<InvalidOperationException>(() =>
            {
                switch (change)
                {
                    case "add": rules.AddRange(new[] { a, b, c }); break;
                    case "toggle": rules.SetEnabled(new[] { a, c }, false); break;
                    case "move": rules.Move(new[] { c }, -1); break;
                    default: rules.RemoveRange(new[] { a, c }); break;
                }
            });

            Assert.Equal(new[] { step, NotifyCollectionChangedAction.Reset }, actions);
            Assert.Equal(change switch
            {
                "move" => new[] { a.Id, c.Id, b.Id },
                "remove" => new[] { b.Id },
                _ => new[] { a.Id, b.Id, c.Id },
            }, rules.Items.Select(rule => rule.Id));
            Assert.Equal(rules.Published(out _).Rules, rules.Items);
            Assert.Equal(change == "toggle" ? new[] { false, true, false } : rules.Items.Select(_ => true),
                rules.Items.Select(rule => rule.Enabled));
            Assert.Equal(rules.Items.Count(rule => rule.Enabled), rules.ActiveRuleCount);
            Assert.Equal(1, heard);
        }

        // A listener waiting on another thread that uses the rules doesn't deadlock; Items shows that change first.
        [Fact]
        public void Rules_ListenersCanWaitForAnotherThreadThatUsesTheRules()
        {
            var owner = new QueuedContext();
            AutoResponderRules rules = OwnedBy(owner);
            AutoResponderRule a = ExactRule("/a"), b = ExactRule("/b");
            var read = new List<string>();
            ((INotifyCollectionChanged)rules.Items).CollectionChanged += (_, _) =>
                read.Add(OnAnotherThread(() =>
                {
                    if (rules.Published(out _).Rules.Count == 1) rules.Add(b);
                    return rules.Export().Contains(b.Id.ToString("D"), StringComparison.Ordinal) ? "both" : "one";
                }));
            rules.PropertyChanged += (_, args) =>
            {
                if (args.PropertyName == nameof(AutoResponderRules.ActiveRuleCount))
                    read.Add(OnAnotherThread(() => $"{rules.LocalNotFound}:{rules.ActiveRuleCount}"));
            };

            rules.Add(a);

            Assert.Equal(new[] { "both", "both", "False:2" }, read);
            Assert.Equal(new[] { a, b }, rules.Items);
            // What the other thread's change posted to the rules' context finds nothing left to show or tell.
            Assert.Equal(1, owner.Pending);
            owner.RunPosted();
            Assert.Equal(new[] { a, b }, rules.Items);
            Assert.Equal(3, read.Count);
        }

        // Matching applies another thread's change at once; Items and listeners show it when the rules' context runs it.
        [Fact]
        public void Rules_ShowChangesMadeOnAnotherThreadOnTheirOwnContext()
        {
            var owner = new QueuedContext();
            AutoResponderRules rules = OwnedBy(owner);
            AutoResponderRule a = ExactRule("/a"), loaded = ExactRule("/loaded");
            var heard = new List<int>();
            rules.PropertyChanged += (_, args) =>
            {
                if (args.PropertyName == nameof(AutoResponderRules.ActiveRuleCount))
                    heard.Add(Environment.CurrentManagedThreadId);
            };

            OnAnotherThread(() => { rules.Add(a); return true; });

            Assert.Same(a, rules.Match("GET", ExampleUrl("/a")));
            Assert.Empty(rules.Items);
            Assert.Empty(heard);
            Assert.Equal(1, owner.Pending);
            owner.RunPosted();
            Assert.Same(a, Assert.Single(rules.Items));
            Assert.Equal(new[] { Environment.CurrentManagedThreadId }, heard);

            // Load from another thread keeps AutoResponder off until the rules' context has shown what it loaded.
            OnAnotherThread(() => { rules.ApplyImportInactive(new AutoResponderRuleSet(new[] { loaded })); return true; });
            rules.Enabled = true;
            Assert.False(rules.Enabled);
            Assert.Same(a, Assert.Single(rules.Items));
            owner.RunPosted();
            Assert.Same(loaded, Assert.Single(rules.Items));
            rules.Enabled = true;
            Assert.Same(loaded, rules.Match("GET", ExampleUrl("/loaded")));
        }

        [Fact]
        public void Rules_AnInactiveImportThatCannotBePostedDoesNotHoldAutoResponderOff()
        {
            AutoResponderRules rules = OwnedBy(new QueuedContext { Refuse = true });
            AutoResponderRule loaded = ExactRule("/loaded");

            Assert.Throws<InvalidOperationException>(() => OnAnotherThread(() =>
            {
                rules.ApplyImportInactive(new AutoResponderRuleSet(new[] { loaded }));
                return true;
            }));

            Assert.False(rules.Enabled);
            rules.Enabled = true;
            Assert.True(rules.Enabled);
            Assert.Same(loaded, Assert.Single(rules.Items));
            Assert.Same(loaded, rules.Match("GET", ExampleUrl("/loaded")));
        }

        // Without a context each change shows on its own thread; another thread's change meanwhile is shown, not lost.
        [Fact]
        public void Rules_WithoutAContextShowChangesThatAnotherThreadMakesMeanwhile()
        {
            AutoResponderRules rules = OnAnotherThread(() => new AutoResponderRules());
            AutoResponderRule a = ExactRule("/a"), b = ExactRule("/b");
            var shown = new List<(AutoResponderRule Rule, int Thread)>();
            ((INotifyCollectionChanged)rules.Items).CollectionChanged += (_, args) =>
            {
                var rule = (AutoResponderRule)args.NewItems[0];
                shown.Add((rule, Environment.CurrentManagedThreadId));
                if (ReferenceEquals(rule, a)) OnAnotherThread(() => { rules.Add(b); return true; });
            };

            rules.Add(a);

            int thread = Environment.CurrentManagedThreadId;
            Assert.Equal(new[] { (a, thread), (b, thread) }, shown);
            Assert.Equal(new[] { a, b }, rules.Items);
        }

        [Fact]
        public void Rules_WithoutAContextShowEveryChangeOfManyThreads()
        {
            AutoResponderRules rules = OnAnotherThread(() => new AutoResponderRules());
            using var start = new Barrier(4);
            ExceptionDispatchInfo failure = null;
            Thread[] threads = Enumerable.Range(0, 4).Select(writer => new Thread(() =>
            {
                try
                {
                    Assert.True(start.SignalAndWait(TimeSpan.FromSeconds(10)));
                    for (int index = 0; index < 32; index++) rules.Add(ExactRule($"/{writer}/{index}"));
                }
                catch (Exception ex) when (!ExceptionUtilities.IsFatal(ex)) { Interlocked.CompareExchange(ref failure, ExceptionDispatchInfo.Capture(ex), null); }
            })
            { IsBackground = true }).ToArray();

            foreach (Thread thread in threads) thread.Start();
            foreach (Thread thread in threads) Assert.True(thread.Join(TimeSpan.FromSeconds(30)));

            failure?.Throw();
            Assert.Equal(128, rules.Items.Count);
            Assert.Equal(rules.Published(out _).Rules, rules.Items);
        }

        // They also leave the rules and the unmatched request policy that the later Load loaded.
        [Fact]
        public void Rules_OverlappingInactiveImportsKeepAutoResponderOffUntilBothAreShown()
        {
            var rules = new AutoResponderRules();
            rules.Add(ExactRule("/old"));
            AutoResponderRule first = ExactRule("/first"), second = ExactRule("/second");
            var enabledDuringFirst = new List<bool>();
            bool loading = false;
            ((INotifyCollectionChanged)rules.Items).CollectionChanged += (_, _) =>
            {
                if (loading) return;
                loading = true;
                rules.ApplyImportInactive(new AutoResponderRuleSet(new[] { second }, localNotFound: true));
                rules.Enabled = true;
                enabledDuringFirst.Add(rules.Enabled);
            };

            rules.ApplyImportInactive(new AutoResponderRuleSet(new[] { first }));

            Assert.Equal(new[] { false }, enabledDuringFirst);
            Assert.False(rules.Enabled);
            Assert.True(rules.LocalNotFound);
            Assert.Same(second, Assert.Single(rules.Items));
            Assert.Null(rules.Match("GET", ExampleUrl("/second")));
            rules.Enabled = true;
            Assert.True(rules.Enabled);
            Assert.Same(second, rules.Match("GET", ExampleUrl("/second")));
        }

        // The change shows the Load, raising its property changes only after Items shows the loaded rules; until then no
        // listener of its Reset or property changes can turn AutoResponder on.
        [Fact]
        public void Rules_AnInactiveImportMadeWhileAnAddIsShownKeepsAutoResponderOffUntilItIsShown()
        {
            var rules = new AutoResponderRules();
            AutoResponderRule added = ExactRule("/added"), loaded = ExactRule("/loaded");
            var enabledOnReset = new List<bool>();
            var heardWithItems = new List<(bool Enabled, bool ItemsShowTheLoad)>();
            bool loading = false;
            ((INotifyCollectionChanged)rules.Items).CollectionChanged += (_, args) =>
            {
                if (args.Action == NotifyCollectionChangedAction.Reset)
                {
                    rules.Enabled = true;
                    enabledOnReset.Add(rules.Enabled);
                    return;
                }
                if (loading) return;
                loading = true;
                rules.ApplyImportInactive(new AutoResponderRuleSet(new[] { loaded }));
            };
            rules.PropertyChanged += (_, args) =>
            {
                if (args.PropertyName != nameof(AutoResponderRules.Enabled)) return;
                rules.Enabled = true;
                heardWithItems.Add((rules.Enabled, rules.Items.Contains(loaded)));
            };

            rules.Add(added);

            Assert.Equal(new[] { false }, enabledOnReset);
            Assert.Equal(new[] { (false, true) }, heardWithItems);
            Assert.False(rules.Enabled);
            Assert.Same(loaded, Assert.Single(rules.Items));
            Assert.Null(rules.Match("GET", ExampleUrl("/loaded")));
            rules.Enabled = true;
            Assert.True(rules.Enabled);
            Assert.Same(loaded, rules.Match("GET", ExampleUrl("/loaded")));
        }

        [Fact]
        public void Rules_PropertyListenersCannotTurnOnRulesThatAreStillLoading()
        {
            var rules = new AutoResponderRules();
            AutoResponderRule loaded = ExactRule("/loaded");
            var enabled = new List<bool>();
            rules.PropertyChanged += (_, args) =>
            {
                if (args.PropertyName != nameof(AutoResponderRules.Enabled)) return;
                rules.Enabled = true;
                enabled.Add(rules.Enabled);
            };

            rules.ApplyImportInactive(new AutoResponderRuleSet(new[] { loaded }));

            Assert.Equal(new[] { false }, enabled);
            Assert.False(rules.Enabled);
            Assert.Null(rules.Match("GET", ExampleUrl("/loaded")));
            rules.Enabled = true;
            Assert.Same(loaded, rules.Match("GET", ExampleUrl("/loaded")));
        }

        // The change waits until all of Load is heard, and Load holds AutoResponder off until that change is heard too.
        [Fact]
        public void Rules_AChangeThatAPropertyListenerMakesDuringALoadDoesNotEndItsHold()
        {
            var rules = new AutoResponderRules();
            AutoResponderRule loaded = ExactRule("/loaded");
            var enabled = new List<bool>();
            var heard = new List<string>();
            int heardEnabled = 0;
            rules.PropertyChanged += (_, args) =>
            {
                heard.Add(args.PropertyName);
                if (args.PropertyName != nameof(AutoResponderRules.Enabled) || ++heardEnabled > 2) return;
                if (heardEnabled == 1) rules.LocalNotFound = true;
                rules.Enabled = true;
                enabled.Add(rules.Enabled);
            };

            rules.ApplyImportInactive(new AutoResponderRuleSet(new[] { loaded }));

            Assert.Equal(new[] { false, false }, enabled);
            string[] properties =
            {
                nameof(AutoResponderRules.Enabled), nameof(AutoResponderRules.LocalNotFound),
                nameof(AutoResponderRules.ActiveRuleCount),
            };
            Assert.Equal(properties.Concat(properties), heard);
            Assert.False(rules.Enabled);
            Assert.True(rules.LocalNotFound);
            Assert.Same(loaded, Assert.Single(rules.Items));
            Assert.Null(rules.Match("GET", ExampleUrl("/loaded")));
            rules.Enabled = true;
            Assert.Same(loaded, rules.Match("GET", ExampleUrl("/loaded")));
        }

        [Fact]
        public void Rules_ShowTheLatestRulesWhenAListenerChangesThemAndThenThrows()
        {
            var rules = new AutoResponderRules();
            AutoResponderRule a = ExactRule("/a"), b = ExactRule("/b"), c = ExactRule("/c");
            bool changed = false;
            ((INotifyCollectionChanged)rules.Items).CollectionChanged += (_, _) =>
            {
                if (changed) return;
                changed = true;
                rules.Add(c);
                throw new InvalidOperationException("Synthetic observer failure.");
            };

            Assert.Throws<InvalidOperationException>(() => rules.AddRange(new[] { a, b }));

            Assert.Equal(new[] { a, b, c }, rules.Items);
            Assert.Equal(rules.Items, rules.Published(out _).Rules);
            Assert.Same(c, rules.Match("GET", ExampleUrl("/c")));
        }

        // Shares its matcher and response instead of validating, decoding and compiling again; each response made is new.
        [Fact]
        public void Rule_TurnedOnOrOffSharesItsResponseButEveryResponseIsNew()
        {
            var rule = new AutoResponderRule("https://example.test/*", "GET", 200, "X-Test: one", "AAEC", 0, bodyIsBase64: true);
            AutoResponderRule off = rule.WithEnabled(false);

            Assert.Same(rule, rule.WithEnabled(true));
            Assert.Same(off, off.WithEnabled(false));
            Assert.False(off.Enabled);
            Assert.Equal(
                (rule.Id, rule.Pattern, rule.Method, rule.MatchMode, rule.MatchComparison,
                    rule.Status, rule.HeadersText, rule.BodyText),
                (off.Id, off.Pattern, off.Method, off.MatchMode, off.MatchComparison,
                    off.Status, off.HeadersText, off.BodyText));
            Assert.Equal(
                (rule.BodyIsBase64, rule.DelayMilliseconds, rule.Action),
                (off.BodyIsBase64, off.DelayMilliseconds, off.Action));
            Assert.False(off.Matches("GET", ExampleUrl("/x")));
            Assert.True(off.WithEnabled(true).Matches("GET", ExampleUrl("/x")));
            foreach (AutoResponderRule source in new[] { rule, off })
            {
                ServerResponse first = source.CreateResponse(new ClientRequest { Version = "HTTP/1.1" });
                first.BodyBytes[0] = 0xFF;
                first.Headers.Add("X-Added", "1");
                ServerResponse second = source.CreateResponse(new ClientRequest { Version = "HTTP/1.1" });
                Assert.Equal(new byte[] { 0, 1, 2 }, second.BodyBytes);
                Assert.False(second.Headers.Contains("X-Added"));
                Assert.Equal("one", second.Headers["X-Test"]);
            }
        }

        // Switching rules with 1 MiB bodies allocates a little for each rule, nowhere near one body.
        [Fact]
        public void Rules_SetEnabledDoesNotCopyLargeResponses()
        {
            var rules = new AutoResponderRules();
            string body = Convert.ToBase64String(new byte[1024 * 1024]);
            rules.AddRange(Enumerable.Range(0, 4).Select(index =>
                new AutoResponderRule($"https://example.test/{index}", "GET", 200, "", body, 0, bodyIsBase64: true)).ToArray());
            IReadOnlyList<AutoResponderRule> current = rules.SetEnabled(rules.Items.ToArray(), false);
            current = rules.SetEnabled(current, true);

            long before = GC.GetAllocatedBytesForCurrentThread();
            for (int i = 0; i < 8; i++) current = rules.SetEnabled(current, i % 2 == 1);
            long allocated = GC.GetAllocatedBytesForCurrentThread() - before;

            Assert.InRange(allocated, 0, 64 * 1024);
            Assert.Equal(current, rules.Items);
        }

        [Theory]
        [InlineData(AutoResponderMatchMode.Exact, "https://EXAMPLE.test/Case?x=1", "https://example.test/Case?x=1", true)]
        [InlineData(AutoResponderMatchMode.Exact, "https://example.test/Case", "https://example.test/case", false)]
        [InlineData(AutoResponderMatchMode.Contains, "/Case?x=", "https://example.test/Case?x=1", true)]
        [InlineData(AutoResponderMatchMode.Contains, "/case", "https://example.test/Case", false)]
        [InlineData(AutoResponderMatchMode.Not, "/health", "https://example.test/api", true)]
        [InlineData(AutoResponderMatchMode.Not, "/health", "https://example.test/health", false)]
        [InlineData(AutoResponderMatchMode.Regex, @"^https://example\.test/Case/\d+$", "https://example.test/Case/42", true)]
        [InlineData(AutoResponderMatchMode.Regex, @"^https://example\.test/Case/\d+$", "https://example.test/Case/x", false)]
        public void Rules_TypedMatchModesUseCanonicalAbsoluteUrls(
            AutoResponderMatchMode mode, string pattern, string requestUrl, bool expected)
        {
            var rules = new AutoResponderRules();
            rules.Add(new AutoResponderRule(pattern, "GET", 200, "", "", 0, matchMode: mode));
            Assert.Equal(expected, rules.Match("GET", new Uri(requestUrl)) != null);
            Assert.Null(rules.Match("POST", new Uri(requestUrl)));
        }

        [Fact]
        public void RuleSets_V4StageIsInertUntilExplicitApplyAndPreservesIdentityAndOrder()
        {
            var source = new AutoResponderRules();
            var exact = new AutoResponderRule("https://example.test/api", "GET", 201, "", "", 0,
                matchMode: AutoResponderMatchMode.Exact, enabled: false);
            var contains = new AutoResponderRule("/api", "*", 202, "", "", 0,
                matchMode: AutoResponderMatchMode.Contains);
            source.Add(exact);
            source.Add(contains);

            var active = new AutoResponderRules();
            var existing = new AutoResponderRule("https://example.test/*", "*", 503, "", "", 0);
            active.Add(existing);
            AutoResponderRuleSet staged = active.StageImport(source.Export());

            Assert.Same(existing, active.Match("GET", new Uri("https://example.test/api")));
            Assert.Equal(2, staged.Rules.Count);
            Assert.Equal(exact.Id, staged.Rules[0].Id);
            Assert.Equal(contains.Id, staged.Rules[1].Id);

            active.ApplyImport(staged);

            Assert.Equal(new[] { exact.Id, contains.Id }, active.Items.Select(rule => rule.Id));
            Assert.Equal(AutoResponderMatchMode.Exact, active.Items[0].MatchMode);
            Assert.False(active.Items[0].Enabled);
            Assert.Equal(202, active.Match("GET", new Uri("https://example.test/api")).Status);
        }

        [Fact]
        public void RuleSets_V1RemainLegacyGlobAndInvalidVersionsDoNotReplaceActiveRules()
        {
            const string v1 = """
                {"version":1,"rules":[{"pattern":"https://example.test/*","method":"GET","status":200,"headers":"","body":"","delayMilliseconds":0,"bodyIsBase64":false}]}
                """;
            var imported = new AutoResponderRules();
            imported.Import(v1);
            AutoResponderRule v1Rule = Assert.Single(imported.Items);
            Assert.Equal(AutoResponderMatchMode.LegacyGlob, v1Rule.MatchMode);
            Assert.True(v1Rule.Enabled);
            Assert.NotEqual(Guid.Empty, v1Rule.Id);

            var active = new AutoResponderRules();
            var existing = new AutoResponderRule("https://example.test/*", "*", 503, "", "", 0);
            active.Add(existing);
            var regexRule = new AutoResponderRules();
            regexRule.Add(new AutoResponderRule("/api", "*", 200, "", "", 0, matchMode: AutoResponderMatchMode.Contains));
            string v3 = regexRule.Export()
                .Replace("\"version\": 4", "\"version\": 3", StringComparison.Ordinal)
                .Replace(",\n      \"matchComparison\": \"Native\"", string.Empty, StringComparison.Ordinal);
            AutoResponderRule v3Rule = Assert.Single(active.StageImport(v3).Rules);
            Assert.Equal(AutoResponderMatchComparison.Native, v3Rule.MatchComparison);
            string invalid = regexRule.Export()
                .Replace("\"pattern\": \"/api\"", "\"pattern\": \"(?<=unsafe)\"", StringComparison.Ordinal)
                .Replace("\"matchMode\": \"Contains\"", "\"matchMode\": \"Regex\"", StringComparison.Ordinal);

            Assert.Throws<ArgumentException>(() => active.StageImport(invalid));
            Assert.Same(existing, active.Match("GET", new Uri("https://example.test/")));

            string actionInV2 = regexRule.Export()
                .Replace("\"version\": 4", "\"version\": 2", StringComparison.Ordinal)
                .Replace(",\n      \"action\": \"Respond\"", string.Empty, StringComparison.Ordinal)
                .Replace(",\n      \"matchComparison\": \"Native\"", string.Empty, StringComparison.Ordinal)
                .Replace("\"status\": 200,", "\"status\": 200,\n      \"action\": \"drop\",", StringComparison.Ordinal);
            Assert.Throws<ArgumentException>(() => active.StageImport(actionInV2));
            Assert.Same(existing, active.Match("GET", new Uri("https://example.test/")));
        }

        [Fact]
        public void RuleSets_V4RejectsDuplicateIdsBeforeApplying()
        {
            var source = new AutoResponderRules();
            source.Add(new AutoResponderRule("https://example.test/one", "GET", 200, "", "", 0));
            source.Add(new AutoResponderRule("https://example.test/two", "GET", 201, "", "", 0));
            string json = source.Export();
            string firstId = source.Items[0].Id.ToString("D");
            string secondId = source.Items[1].Id.ToString("D");
            json = json.Replace(secondId, firstId, StringComparison.Ordinal);

            var active = new AutoResponderRules();
            var existing = new AutoResponderRule("https://example.test/*", "*", 503, "", "", 0);
            active.Add(existing);

            Assert.Throws<ArgumentException>(() => active.StageImport(json));
            Assert.Same(existing, active.Match("GET", new Uri("https://example.test/")));
        }

        [Theory]
        [InlineData(AutoResponderAction.Drop)]
        [InlineData(AutoResponderAction.Reset)]
        public void RuleSets_V4RoundTripsTerminalActionsWithoutResponseData(AutoResponderAction action)
        {
            var source = new AutoResponderRules();
            var rule = new AutoResponderRule("https://example.test/terminal", "GET", 0, "", "", 25,
                action: action);
            source.Add(rule);

            AutoResponderRules restored = new();
            restored.Import(source.Export());
            AutoResponderRule imported = Assert.Single(restored.Items);
            AutoResponderDecision decision = restored.Evaluate("GET", new Uri("https://example.test/terminal"));

            Assert.Equal(action, imported.Action);
            Assert.Equal(rule.Id, imported.Id);
            Assert.Equal(0, imported.Status);
            Assert.Equal(25, imported.DelayMilliseconds);
            Assert.True(decision.Matched);
            Assert.False(decision.Respond);
            Assert.Null(decision.Status);
            Assert.Throws<InvalidOperationException>(() =>
                decision.CreateResponse(new ClientRequest { Version = "HTTP/1.1" }));
        }

        [Theory]
        [InlineData(AutoResponderAction.Drop)]
        [InlineData(AutoResponderAction.Reset)]
        public void Rule_RejectsResponseDataForTerminalActions(AutoResponderAction action)
        {
            Assert.Throws<ArgumentException>(() =>
                new AutoResponderRule("https://example.test/terminal", "GET", 0, "", "body", 0, action: action));
            Assert.Throws<ArgumentException>(() =>
                new AutoResponderRule("https://example.test/terminal", "GET", 200, "", "", 0, action: action));
        }

        [Fact]
        public void MissPolicy_IsStagedWithRulesAndClearedByLegacyImport()
        {
            var rules = new AutoResponderRules();
            var url = new Uri("http://127.0.0.1/not-matched");
            var staged = rules.StageImport("""{"version":2,"unmatched":"local404","rules":[]}""");
            Assert.False(rules.Evaluate("GET", url).Respond);
            rules.ApplyImport(staged);
            Assert.True(rules.Evaluate("GET", url).LocalMiss);
            Assert.False(rules.Evaluate("GET", new Uri("ws://127.0.0.1/ws")).Respond);
            var restored = new AutoResponderRules();
            restored.Import(rules.Export());
            Assert.True(restored.Evaluate("GET", url).LocalMiss);
            rules.Enabled = false;
            Assert.False(rules.Evaluate("GET", url).Respond);
            rules.Enabled = true;
            rules.Import("""{"version":1,"rules":[]}""");
            Assert.False(rules.Evaluate("GET", url).Respond);
            Assert.Throws<ArgumentException>(() => rules.StageImport("""{"version":2,"unmatched":"typo","rules":[]}"""));
        }

        [Theory]
        [InlineData("http://127.0.0.1/next")]
        [InlineData("//127.0.0.1/next")]
        [InlineData("/\\other")]
        [InlineData("/next\r\n")]
        [InlineData("/next#fragment")]
        public void RedirectShorthand_RejectsAnythingOtherThanAnOriginRelativePath(string path)
        {
            var rules = new AutoResponderRules();
            Assert.Throws<ArgumentException>(() => rules.StageImport(RedirectFile("http://127.0.0.1/mock", path)));
        }

        private static Uri ExampleUrl(string path) => new("https://example.test" + path);

        private static AutoResponderRule ExactRule(string path, Guid? id = null) =>
            new("https://example.test" + path, "GET", 200, "", "", 0, matchMode: AutoResponderMatchMode.Exact, id: id);

        // Fails when read does not finish in time, for instance waiting for a lock that the calling thread holds.
        private static T OnAnotherThread<T>(Func<T> read)
        {
            T value = default;
            ExceptionDispatchInfo failure = null;
            var thread = new Thread(() =>
            {
                try { value = read(); }
                catch (Exception ex) when (!ExceptionUtilities.IsFatal(ex)) { failure = ExceptionDispatchInfo.Capture(ex); }
            })
            { IsBackground = true };
            thread.Start();
            Assert.True(thread.Join(TimeSpan.FromSeconds(10)), "The read waited for the calling thread.");
            failure?.Throw();
            return value;
        }

        // So that their Items changes on OWNER.
        private static AutoResponderRules OwnedBy(SynchronizationContext owner)
        {
            SynchronizationContext previous = SynchronizationContext.Current;
            SynchronizationContext.SetSynchronizationContext(owner);
            try { return new AutoResponderRules(); }
            finally { SynchronizationContext.SetSynchronizationContext(previous); }
        }

        // A synchronization context that keeps what is posted to it until the test runs it, or that refuses it.
        private sealed class QueuedContext : SynchronizationContext
        {
            private readonly Queue<(SendOrPostCallback Callback, object State)> _posted = new();

            internal bool Refuse { get; init; }

            internal int Pending
            {
                get { lock (_posted) return _posted.Count; }
            }

            public override void Post(SendOrPostCallback d, object state)
            {
                if (Refuse) throw new InvalidOperationException("Synthetic post failure.");
                lock (_posted) _posted.Enqueue((d, state));
            }

            internal void RunPosted()
            {
                while (true)
                {
                    (SendOrPostCallback Callback, object State) work;
                    lock (_posted)
                    {
                        if (_posted.Count == 0) return;
                        work = _posted.Dequeue();
                    }
                    work.Callback(work.State);
                }
            }
        }

        private static string RedirectFile(string pattern, string path) =>
            System.Text.Json.JsonSerializer.Serialize(new
            {
                version = 2, unmatched = "local404",
                rules = new[] { new { pattern, method = "GET", id = "40dcc60d-e006-4a56-ab38-c6d78ac32212",
                    matchMode = "Exact", enabled = true, redirectPath = path } },
            });

        [Fact]
        public void RuleSets_ImportPublishesCompleteSnapshotEvenWhenResetObserverThrows()
        {
            var active = new AutoResponderRules();
            var existing = new AutoResponderRule("https://example.test/*", "*", 503, "", "", 0);
            active.Add(existing);
            var incoming = new AutoResponderRules();
            var first = new AutoResponderRule("https://example.test/*", "GET", 201, "", "", 0);
            var second = new AutoResponderRule("https://example.test/*", "POST", 202, "", "", 0);
            incoming.Add(first);
            incoming.Add(second);
            AutoResponderRuleSet staged = active.StageImport(incoming.Export());
            ((INotifyCollectionChanged)active.Items).CollectionChanged += (_, args) =>
            {
                if (args.Action == NotifyCollectionChangedAction.Reset)
                    throw new InvalidOperationException("Synthetic reset observer failure.");
            };

            Assert.Throws<InvalidOperationException>(() => active.ApplyImport(staged));

            Assert.Equal(2, active.Items.Count);
            Assert.Equal(201, active.Match("GET", new Uri("https://example.test/")).Status);
            Assert.Equal(202, active.Match("POST", new Uri("https://example.test/")).Status);
        }

        [Fact]
        public async Task Rules_MatchesPublishedSnapshotWhileRulesChange()
        {
            var rules = new AutoResponderRules();
            var first = new AutoResponderRule("https://example.com/*", "*", 429, "", "", 0);
            var second = new AutoResponderRule("https://example.com/*", "*", 503, "", "", 0, id: first.Id);
            rules.Add(first);
            var url = new Uri("https://example.com/");
            using var step = new Barrier(2);

            Task writer = Task.Factory.StartNew(() =>
            {
                AutoResponderRule current = first;
                for (int i = 0; i < 256; i++)
                {
                    Assert.True(step.SignalAndWait(TimeSpan.FromSeconds(10)));
                    AutoResponderRule next = ReferenceEquals(current, first) ? second : first;
                    rules.Replace(current, next);
                    current = next;
                }
            }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
            Task reader = Task.Factory.StartNew(() =>
            {
                for (int i = 0; i < 256; i++)
                {
                    Assert.True(step.SignalAndWait(TimeSpan.FromSeconds(10)));
                    AutoResponderRule matched = rules.Match("GET", url);
                    Assert.True(ReferenceEquals(matched, first) || ReferenceEquals(matched, second));
                }
            }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);

            await Task.WhenAll(writer, reader);
        }

        [Fact]
        public void Rules_CanBeDisabledWithoutLosingRules()
        {
            var rules = new AutoResponderRules();
            rules.Add(new AutoResponderRule("https://EXAMPLE.com/Case/*", "*", 200, "", "", 0));
            Assert.NotNull(rules.Match("GET", new Uri("https://example.com/Case/x")));
            Assert.Null(rules.Match("GET", new Uri("https://example.com/case/x")));
            rules.Enabled = false;
            Assert.Null(rules.Match("GET", new Uri("https://example.com/Case/x")));
            rules.Enabled = true;
            Assert.Single(rules.Items);
        }

        [Theory]
        [InlineData("https://example.com:443/path", "https://example.com/path")]
        [InlineData("http://example.com:80/path", "http://example.com/path")]
        [InlineData("https://example.com", "https://example.com/")]
        [InlineData("https://example.com?x=1", "https://example.com/?x=1")]
        [InlineData("https://*.example.com?x=*", "https://api.example.com/?x=1")]
        [InlineData("https://*.example.test", "https://api.example.test/")]
        [InlineData("https://*.example.test:443", "https://api.example.test/")]
        [InlineData("http://*.example.test:80", "http://api.example.test/")]
        [InlineData("https://*.example.test:443?x=*", "https://api.example.test/?x=1")]
        [InlineData("https://*.example.test:8443", "https://api.example.test:8443/")]
        public void Rules_NormalizeLiteralAuthority(string pattern, string requestUrl)
        {
            var rules = new AutoResponderRules();
            rules.Add(new AutoResponderRule(pattern, "GET", 200, "", "", 0));
            Assert.NotNull(rules.Match("GET", new Uri(requestUrl)));
        }

        [Fact]
        public void WildcardAuthority_DoesNotMatchDifferentPort()
        {
            var rules = new AutoResponderRules();
            rules.Add(new AutoResponderRule("https://*.example.test:443", "GET", 200, "", "", 0));
            Assert.Null(rules.Match("GET", new Uri("https://api.example.test:8443/")));
        }

        [Theory]
        [InlineData("https://api.example.test/Case/status", true)]
        [InlineData("https://API.EXAMPLE.TEST/Case/status", true)]
        [InlineData("https://one.two.example.test/Case/nested/status?x=1", true)]
        [InlineData("https://api.example.test/case/status", false)]
        [InlineData("https://unrelated.test/Case/status", false)]
        [InlineData("https://unrelated.test/path.example.test/Case/status", false)]
        [InlineData("https://unrelated.test/?next=api.example.test/Case/status", false)]
        [InlineData("https://unrelated.test/#api.example.test/Case/status", false)]
        public void Rules_HostWildcardStaysWithinAuthority(string requestUrl, bool shouldMatch)
        {
            var rules = new AutoResponderRules();
            rules.Add(new AutoResponderRule("https://*.example.test/Case/*", "GET", 200, "", "", 0));
            Assert.Equal(shouldMatch, rules.Match("GET", new Uri(requestUrl)) != null);
        }

        [Fact]
        public void Rule_PreservesBinaryResponseBody()
        {
            var rule = new AutoResponderRule("https://example.com/*", "*", 200,
                "Content-Type: application/octet-stream", "AP8B", 0, bodyIsBase64: true);
            ServerResponse response = rule.CreateResponse(new ClientRequest { Version = "HTTP/1.1" });
            Assert.Equal(new byte[] { 0, 255, 1 }, response.BodyBytes);
            Assert.Equal("3", response.ContentHeaders["Content-Length"]);
        }

        [Theory]
        [InlineData(204)]
        [InlineData(304)]
        public void BodylessStatus_OmitsContentLength(int status)
        {
            var rule = new AutoResponderRule("https://example.com/*", "*", status, "", "", 0);
            ServerResponse response = rule.CreateResponse(new ClientRequest { Version = "HTTP/1.1" });
            Assert.False(response.ContentHeaders.Contains("Content-Length"));
        }

        [Theory]
        [InlineData(204)]
        [InlineData(205)]
        [InlineData(304)]
        public void BodylessStatus_RejectsNonEmptyBody(int status)
        {
            ArgumentException error = Assert.Throws<ArgumentException>(() =>
                new AutoResponderRule("https://example.com/*", "*", status, "", "body", 0));
            Assert.Equal("body", error.ParamName);
        }

        [Fact]
        public void RuleSets_RoundTripAndRejectInvalidInputWithoutReplacingRules()
        {
            var rules = new AutoResponderRules();
            rules.Add(new AutoResponderRule("https://example.com/*", "POST", 429, "Retry-After: 3", "AP8B", 15, true));
            string json = rules.Export();
            var restored = new AutoResponderRules();
            restored.Import(json);
            AutoResponderRule rule = Assert.Single(restored.Items);
            Assert.True(rule.BodyIsBase64);
            Assert.Equal("AP8B", rule.BodyText);
            Assert.Equal(15, rule.DelayMilliseconds);
            Assert.Throws<ArgumentException>(() => restored.Import("{\"rules\":[{\"pattern\":\"invalid\"}]}"));
            Assert.Same(rule, Assert.Single(restored.Items));
        }

        [Fact]
        public void RuleSets_RejectExportsTooLargeToLoad()
        {
            var rules = new AutoResponderRules();
            string body = Convert.ToBase64String(new byte[1024 * 1024]);
            for (int i = 0; i < 4; i++)
                rules.Add(new AutoResponderRule($"https://example.com/{i}", "GET", 200, "", body, 0, true));
            Assert.Throws<ArgumentException>(() => rules.Export());
        }

        [Fact]
        public void RuleSets_ExportEnforcesExactEncodedByteLimit()
        {
            const int limit = 4 * 1024 * 1024;
            var empty = new AutoResponderRules();
            empty.Add(new AutoResponderRule("https://example.com/", "GET", 200, "X-Fill: ", "", 0));
            int padding = limit - Encoding.UTF8.GetByteCount(empty.Export());
            var rules = new AutoResponderRules();
            rules.Add(new AutoResponderRule("https://example.com/", "GET", 200, "X-Fill: " + new string('a', padding), "", 0));
            string json = rules.Export();
            Assert.Equal(limit, Encoding.UTF8.GetByteCount(json));
            var restored = new AutoResponderRules();
            restored.Import(json);
            Assert.Equal(rules.Items[0].HeadersText, Assert.Single(restored.Items).HeadersText);
            rules.Replace(rules.Items[0], new AutoResponderRule("https://example.com/", "GET", 200,
                "X-Fill: " + new string('a', padding + 1), "", 0, id: rules.Items[0].Id));
            Assert.Throws<ArgumentException>(() => rules.Export());
        }

        [Fact]
        public void RuleSets_ExportRoundTripsEscapesAndSurrogatePairsAcrossChunks()
        {
            string body = new string('a', 4095) + "\U0001F600\"\\\n\u00e9";
            var rules = new AutoResponderRules();
            rules.Add(new AutoResponderRule("https://example.com/", "GET", 200, "", body, 0));
            var restored = new AutoResponderRules();
            restored.Import(rules.Export());
            Assert.Equal(body, Assert.Single(restored.Items).BodyText);
        }

        [Fact]
        public void RuleSets_ExportCountsEscapedBytes()
        {
            var rules = new AutoResponderRules();
            string body = new string('\u00e9', 500000);
            for (int i = 0; i < 2; i++)
                rules.Add(new AutoResponderRule($"https://example.com/{i}", "GET", 200, "", body, 0));
            Assert.Throws<ArgumentException>(() => rules.Export());
        }

        [Theory]
        [InlineData("", "GET", 200, "", 0)]
        [InlineData("https://example.com/*", "BAD METHOD", 200, "", 0)]
        [InlineData("https://example.com/*", "GET", 101, "", 0)]
        [InlineData("https://example.com/*", "GET", 200, "Broken header", 0)]
        [InlineData("https://example.com/*", "GET", 200, "Content-Length: 42", 0)]
        [InlineData("https://example.com/*", "GET", 200, "X-Test: value\u0001", 0)]
        [InlineData("https://example.com/*", "GET", 200, "X-Test: \u00e9", 0)]
        [InlineData("https://example.com/*", "GET", 200, "", -1)]
        public void Rule_RejectsInvalidInput(string pattern, string method, int status, string headers, int delay)
        {
            Assert.Throws<ArgumentException>(() => new AutoResponderRule(pattern, method, status, headers, "body", delay));
        }

        [Theory]
        [InlineData(AutoResponderScenario.Throttled, 429)]
        [InlineData(AutoResponderScenario.Unauthorized, 401)]
        [InlineData(AutoResponderScenario.Unavailable, 503)]
        [InlineData(AutoResponderScenario.Delayed, 200)]
        public void Scenarios_CreateEditableRules(AutoResponderScenario scenario, int status)
        {
            AutoResponderRule rule = AutoResponderRule.FromScenario(scenario, "https://example.com/*");
            Assert.Equal(status, rule.Status);
            Assert.Equal(scenario == AutoResponderScenario.Delayed ? 5000 : 0, rule.DelayMilliseconds);
        }

        [Theory]
        [InlineData("http11")]
        [InlineData("https11")]
        [InlineData("https2")]
        public async Task MatchingRequest_ReturnsMockWithoutContactingOrigin(string route)
        {
            (Version version, bool tls) = Route(route);
            int calls = 0;
            await using var origin = await LoopbackOrigin.StartAsync(context =>
            {
                Interlocked.Increment(ref calls);
                context.Response.StatusCode = 204;
                return Task.CompletedTask;
            }, useTls: tls);
            await using var proxy = await ProxyTestHarness.StartAsync();
            proxy.Proxy.AutoResponder.Add(new AutoResponderRule(origin.Url("/mock*"), "POST", 429,
                "Retry-After: 4\r\nContent-Type: text/plain", "try later", 0));
            using HttpClient client = proxy.CreateClient();
            using var request = NewRequest(HttpMethod.Post, origin.Url("/mock"), version);
            using HttpResponseMessage response = await client.SendAsync(request);
            Assert.Equal(HttpStatusCode.TooManyRequests, response.StatusCode);
            Assert.Equal("try later", await response.Content.ReadAsStringAsync());
            Assert.Equal("4", response.Headers.GetValues("Retry-After").Single());
            if (route == "http11") Assert.True(response.Headers.ConnectionClose);
            Assert.Equal(0, calls);
            ServerResponse captured = await WaitForCapturedResponseAsync(proxy);
            Assert.Equal("429", captured.Status);
            Assert.Equal("try later", Encoding.UTF8.GetString(captured.BodyBytes));
        }

        [Theory]
        [InlineData("http11")]
        [InlineData("https11")]
        [InlineData("https2")]
        public async Task UnauthorizedPreset_ReturnsAuthenticationChallenge(string route)
        {
            (Version version, bool tls) = Route(route);
            await using var proxy = await ProxyTestHarness.StartAsync();
            string url = (tls ? "https" : "http") + "://api.example.test/";
            proxy.Proxy.AutoResponder.Add(AutoResponderRule.FromScenario(AutoResponderScenario.Unauthorized,
                (tls ? "https" : "http") + "://*.example.test"));
            using HttpClient client = proxy.CreateClient();
            using var request = NewRequest(HttpMethod.Get, url, version);
            using HttpResponseMessage response = await client.SendAsync(request);
            Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
            Assert.Equal("Basic realm=\"XMAT\"", Assert.Single(response.Headers.WwwAuthenticate).ToString());
        }

        [Fact]
        public async Task WildcardRootMock_ClosesConnectionAndSubsequentRequestReachesOrigin()
        {
            await using var origin = await LoopbackOrigin.StartAsync();
            await using var proxy = await ProxyTestHarness.StartAsync();
            proxy.Proxy.AutoResponder.Add(new AutoResponderRule($"http://*:{origin.Port}", "GET", 200, "", "mock", 0));
            using HttpClient client = proxy.CreateClient();
            using (HttpResponseMessage response = await client.GetAsync(origin.Url("/")))
            {
                Assert.Equal("mock", await response.Content.ReadAsStringAsync());
                Assert.True(response.Headers.ConnectionClose);
                Assert.Empty(origin.Requests);
            }
            Assert.Equal("origin-ok", await client.GetStringAsync(origin.Url("/other")));
            Assert.Single(origin.Requests);
        }

        [Theory]
        [InlineData("http11")]
        [InlineData("https2")]
        public async Task RedirectAndLocalMiss_DoNotContactOriginAndHaveDistinctProvenance(string route)
        {
            (Version version, bool tls) = Route(route);
            await using var origin = await LoopbackOrigin.StartAsync(useTls: tls);
            using var certificate = ProxyTestHarness.CreateCertificate();
            await using LiveProxyCapture capture = await LiveProxyCapture.StartAsync(certificate);
            var rules = capture.Controller.AutoResponder;
            rules.Import(RedirectFile(origin.Url("/mock"), "/next"));
            using HttpClient client = capture.CreateClient();
            using var request = NewRequest(HttpMethod.Get, origin.Url("/mock"), version);
            using HttpResponseMessage response = await client.SendAsync(request);
            // The test client follows the redirect; its follow-up GET is served by the miss policy.
            Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
            Assert.Equal("/next", response.RequestMessage.RequestUri.AbsolutePath);
            Assert.Empty(await response.Content.ReadAsByteArrayAsync());
            Assert.Empty(origin.Requests);
            await capture.Controller.StopProxyAsync().WaitAsync(LiveProxyCapture.StopBudget);
            var redirect = new ProxyConnectionModel(capture.RowFor("/mock"));
            var miss = new ProxyConnectionModel(capture.RowFor("/next"));
            Assert.Equal("302", redirect.Status);
            Assert.Equal(ResponseIntervention.ForAutoResponder(Assert.Single(rules.Published(out _).Rules).Id),
                redirect.ResponseIntervention);
            Assert.Equal("404", miss.Status);
            Assert.Equal(ResponseIntervention.AutoResponderMiss, miss.ResponseIntervention);
        }

        [Theory]
        [InlineData("http11")]
        [InlineData("https11")]
        [InlineData("https2")]
        public async Task UnmatchedAndDisabledRules_ForwardRequestsNormally(string route)
        {
            (Version version, bool tls) = Route(route);
            int calls = 0;
            await using var origin = await LoopbackOrigin.StartAsync(context =>
            {
                Interlocked.Increment(ref calls);
                context.Response.StatusCode = 204;
                return Task.CompletedTask;
            }, useTls: tls);
            await using var proxy = await ProxyTestHarness.StartAsync();
            proxy.Proxy.AutoResponder.Add(new AutoResponderRule(origin.Url("/mock"), "*", 503, "", "offline", 0));
            using HttpClient client = proxy.CreateClient();
            using (var request = NewRequest(HttpMethod.Get, origin.Url("/other"), version))
            using (var response = await client.SendAsync(request)) Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);
            proxy.Proxy.AutoResponder.Enabled = false;
            using (var request = NewRequest(HttpMethod.Get, origin.Url("/mock"), version))
            using (var response = await client.SendAsync(request)) Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);
            Assert.Equal(2, calls);
        }

        [Theory]
        [InlineData("http11", "/path.example.test/mock")]
        [InlineData("http11", "/?next=api.example.test/mock")]
        [InlineData("https11", "/path.example.test/mock")]
        [InlineData("https11", "/?next=api.example.test/mock")]
        [InlineData("https2", "/path.example.test/mock")]
        [InlineData("https2", "/?next=api.example.test/mock")]
        public async Task HostWildcard_DoesNotMatchPathOrQueryOnAnotherHost(string route, string path)
        {
            (Version version, bool tls) = Route(route);
            int calls = 0;
            await using var origin = await LoopbackOrigin.StartAsync(context =>
            {
                Interlocked.Increment(ref calls);
                context.Response.StatusCode = 204;
                return Task.CompletedTask;
            }, useTls: tls);
            await using var proxy = await ProxyTestHarness.StartAsync();
            proxy.Proxy.AutoResponder.Add(new AutoResponderRule(
                (tls ? "https" : "http") + "://*.example.test/*", "GET", 503, "", "offline", 0));
            using HttpClient client = proxy.CreateClient();
            using var request = NewRequest(HttpMethod.Get, origin.Url(path), version);
            using HttpResponseMessage response = await client.SendAsync(request);
            Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);
            Assert.Equal(1, calls);
        }

        [Theory]
        [InlineData("http10")]
        [InlineData("http11")]
        [InlineData("https11")]
        [InlineData("https2")]
        public async Task HeadMock_SendsNoBodyButPreservesRepresentationLength(string route)
        {
            (Version version, bool tls) = Route(route);
            await using var origin = await LoopbackOrigin.StartAsync(useTls: tls);
            await using var proxy = await ProxyTestHarness.StartAsync();
            proxy.Proxy.AutoResponder.Add(new AutoResponderRule(origin.Url("/head"), "HEAD", 200, "", "hello", 0));
            using HttpClient client = proxy.CreateClient();
            using var request = NewRequest(HttpMethod.Head, origin.Url("/head"), version);
            using HttpResponseMessage response = await client.SendAsync(request);
            Assert.Equal(5, response.Content.Headers.ContentLength);
            Assert.Empty(await response.Content.ReadAsByteArrayAsync());
        }

        [Theory]
        [InlineData("HTTP/1.0", "GET", 200, "hello", "5", "hello")]
        [InlineData("HTTP/1.0", "HEAD", 200, "hello", "5", "")]
        [InlineData("HTTP/1.0", "GET", 204, "", null, "")]
        [InlineData("HTTP/1.0", "GET", 205, "", "0", "")]
        [InlineData("HTTP/1.0", "GET", 304, "", null, "")]
        [InlineData("HTTP/1.1", "GET", 200, "hello", "5", "hello")]
        [InlineData("HTTP/1.1", "HEAD", 200, "hello", "5", "")]
        [InlineData("HTTP/1.1", "GET", 204, "", null, "")]
        [InlineData("HTTP/1.1", "GET", 205, "", "0", "")]
        [InlineData("HTTP/1.1", "GET", 304, "", null, "")]
        public async Task MockFramingMatchesMethodStatusAndProtocol(
            string version, string method, int status,
            string ruleBody, string contentLength, string expectedBody)
        {
            await using var origin = await LoopbackOrigin.StartAsync();
            await using var proxy = await ProxyTestHarness.StartAsync();
            proxy.Proxy.AutoResponder.Add(new AutoResponderRule(origin.Url("/raw"), method, status, "", ruleBody, 0));

            RawResponse response = await SendRawThroughProxyAsync(proxy.Port, origin.Port, version, method);

            Assert.StartsWith($"{version} {status} ", response.StatusLine, StringComparison.Ordinal);
            Assert.Null(response.Header("Transfer-Encoding"));
            Assert.Equal(contentLength, response.Header("Content-Length"));
            Assert.Equal(expectedBody, response.Body);
            Assert.Empty(origin.Requests);
        }

        [Theory]
        [InlineData("http11")]
        [InlineData("https11")]
        [InlineData("https2")]
        public async Task MockResponse_IsRecordedInLiveCapture(string route)
        {
            (Version version, bool tls) = Route(route);
            using var certificate = ProxyTestHarness.CreateCertificate();
            await using LiveProxyCapture capture = await LiveProxyCapture.StartAsync(certificate);
            string url = (tls ? "https" : "http") + "://mock.example/path";
            var rule = new AutoResponderRule(url, "GET", 503, "Content-Type: text/plain", "offline", 0);
            capture.Controller.AutoResponder.Add(rule);
            using HttpClient client = capture.CreateClient();
            using var request = NewRequest(HttpMethod.Get, url, version);
            using HttpResponseMessage response = await client.SendAsync(request);
            Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
            await capture.Controller.StopProxyAsync().WaitAsync(LiveProxyCapture.StopBudget);
            IDataRecord record = capture.RowFor("/path");
            var row = new ProxyConnectionModel(record);
            Assert.Equal("503", row.Status);
            Assert.Equal("offline", Encoding.UTF8.GetString(row.ResponseBody));
            Assert.True(row.HasRecordedResponseTimestamp);
            Assert.Equal(ResponseIntervention.ForAutoResponder(rule.Id), row.ResponseIntervention);
        }

        [Fact]
        public async Task DelayedRule_WaitsBeforeSendingWithoutCallingOrigin()
        {
            int calls = 0;
            await using var origin = await LoopbackOrigin.StartAsync(context =>
            {
                Interlocked.Increment(ref calls);
                return Task.CompletedTask;
            });
            await using var proxy = await ProxyTestHarness.StartAsync();
            proxy.Proxy.AutoResponder.Add(new AutoResponderRule(origin.Url("/delay"), "*", 200, "", "delayed", 250));
            using HttpClient client = proxy.CreateClient();
            Stopwatch watch = Stopwatch.StartNew();
            using HttpResponseMessage response = await client.GetAsync(origin.Url("/delay"));
            Assert.True(watch.Elapsed >= TimeSpan.FromMilliseconds(200));
            Assert.Equal("delayed", await response.Content.ReadAsStringAsync());
            Assert.Equal(0, calls);
        }

        [Theory]
        [InlineData(AutoResponderAction.Drop)]
        [InlineData(AutoResponderAction.Reset)]
        public async Task FailureActions_TerminatePlainHttpWithoutContactingOrigin(AutoResponderAction action)
        {
            await using var origin = await LoopbackOrigin.StartAsync();
            await using var proxy = await ProxyTestHarness.StartAsync();
            proxy.Proxy.AutoResponder.Add(new AutoResponderRule(
                origin.Url("/failure"), "GET", 0, "", "", 0, action: action));
            using var client = new TcpClient();
            await client.ConnectAsync(IPAddress.Loopback, proxy.Port);
            NetworkStream stream = client.GetStream();
            string authority = $"127.0.0.1:{origin.Port}";
            byte[] request = Encoding.ASCII.GetBytes(
                $"GET http://{authority}/failure HTTP/1.1\r\nHost: {authority}\r\nConnection: keep-alive\r\n\r\n");
            await stream.WriteAsync(request);
            await stream.FlushAsync();

            using var response = new MemoryStream();
            var buffer = new byte[1024];
            bool reset = false;
            try
            {
                while (true)
                {
                    int count = await stream.ReadAsync(buffer).AsTask().WaitAsync(TimeSpan.FromSeconds(5));
                    if (count == 0) break;
                    response.Write(buffer, 0, count);
                }
            }
            catch (Exception ex) when (
                action == AutoResponderAction.Reset &&
                (ex is SocketException { SocketErrorCode: SocketError.ConnectionReset } ||
                 ex is IOException { InnerException: SocketException { SocketErrorCode: SocketError.ConnectionReset } }))
            {
                reset = true;
            }

            Assert.Empty(response.ToArray());
            Assert.Equal(action == AutoResponderAction.Reset, reset);
            Assert.Empty(origin.Requests);
            Assert.Single(proxy.CapturedRequests);
        }

        [Theory]
        [InlineData(AutoResponderAction.Drop)]
        [InlineData(AutoResponderAction.Reset)]
        public async Task FailureActions_AbortOnlyMatchingHttp2Stream(AutoResponderAction action)
        {
            await using var origin = await LoopbackOrigin.StartAsync(useTls: true);
            await using var proxy = await ProxyTestHarness.StartAsync();
            proxy.Proxy.AutoResponder.Add(new AutoResponderRule(
                origin.Url("/failure"), "GET", 0, "", "", 0, action: action));
            using var client = new HttpClient(new HttpClientHandler
            {
                Proxy = new WebProxy($"http://127.0.0.1:{proxy.Port}"),
                UseProxy = true,
                MaxConnectionsPerServer = 1,
                ServerCertificateCustomValidationCallback = (_, _, _, _) => true,
            });
            using var failedRequest = NewRequest(HttpMethod.Get, origin.Url("/failure"), HttpVersion.Version20);
            await Assert.ThrowsAsync<HttpRequestException>(() => client.SendAsync(failedRequest));

            using var healthyRequest = NewRequest(HttpMethod.Get, origin.Url("/healthy"), HttpVersion.Version20);
            using HttpResponseMessage healthy = await client.SendAsync(healthyRequest);
            Assert.Equal(HttpStatusCode.OK, healthy.StatusCode);
            Assert.Equal("/healthy", Assert.Single(origin.Requests).Path);
            Assert.Equal(2, proxy.CapturedRequestProcessContexts.Count);
            Assert.Equal(
                proxy.CapturedRequestProcessContexts.First().ConnectionToken,
                proxy.CapturedRequestProcessContexts.Last().ConnectionToken);
        }

        [Fact]
        public async Task DelayedFailureAction_IsCancelledWhenCaptureProxyStops()
        {
            await using var origin = await LoopbackOrigin.StartAsync();
            using var certificate = ProxyTestHarness.CreateCertificate();
            await using var capture = await LiveProxyCapture.StartAsync(certificate);
            capture.Controller.AutoResponder.Add(new AutoResponderRule(
                origin.Url("/delayed-terminal"), "GET", 0, "", "", 300_000,
                action: AutoResponderAction.Drop));
            using HttpClient client = capture.CreateClient();
            Task<HttpResponseMessage> pending = client.GetAsync(origin.Url("/delayed-terminal"));
            await Task.Delay(250);
            Assert.False(pending.IsCompleted);

            await capture.Controller.StopProxyAsync().WaitAsync(LiveProxyCapture.StopBudget);
            Exception completion = await Record.ExceptionAsync(
                () => pending.WaitAsync(TimeSpan.FromSeconds(5)));
            Assert.NotNull(completion);
            Assert.True(completion is HttpRequestException or OperationCanceledException);
            Assert.Empty(origin.Requests);
            var row = new ProxyConnectionModel(capture.RowFor("/delayed-terminal"));
            Assert.Equal(ResponseInterventionKind.Unknown, row.ResponseIntervention.Kind);
            Assert.False(row.HasRecordedResponseTimestamp);
        }

    }
}
