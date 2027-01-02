using System.IO.MemoryMappedFiles;
using System.Text.RegularExpressions;
using DcsVr.Core;
using DcsVr.Core.Bindings;

namespace DcsVr.Tests;

/// <summary>Joystick and keyboard combinations (DcsVr.Core.Bindings): what is held, which combination a press completes,
/// recording, the file and the bridge key's order. Raw Input, DirectInput and SendInput themselves need a PC with devices.</summary>
static class BindingsTests
{
    const string Stick = "{11111111-0000-0000-0000-000000000000}", Throttle = "{22222222-0000-0000-0000-000000000000}";
    static BindingInput Key(int key) => BindingInput.OfKey(key);
    static BindingInput Button(string guid, int button, string name = "Stick") => BindingInput.OfButton(guid, name, button);

    sealed class FakeKeyboard : IKeyOutput
    {
        public HashSet<int> Down = []; public List<string> Sent = []; public int Time; public Action<int>? At;
        public bool Refuses;
        public bool Send(int key, bool down) { if (Refuses) return false; Sent.Add((down ? "+" : "-") + key.ToString("X2")); if (down) Down.Add(key); else Down.Remove(key); return true; }
        public bool IsDown(int key) => Down.Contains(key);
        public void Wait(int milliseconds) { Time += milliseconds; At?.Invoke(Time); }
    }

    public static void Register(Action<string, Action> test, Action<bool, string> require, string root, string repository)
    {
        void Same(IEnumerable<string> actual, string expected, string what) { var text = string.Join(" ", actual); require(text == expected, $"{what}: \"{text}\", not \"{expected}\""); }

        test("Bindings: the modifiers are one key each, whichever side, and repeats are not reported", () =>
        {
            var keyboard = new KeyboardTracker();
            string Apply(int vk, int scan, int flags) => keyboard.Apply(vk, scan, flags) is { } c ? (c.Down ? "+" : "-") + c.Input : ".";
            // Left Ctrl, right Ctrl (E0), left up, right up; right Shift by its scan code; right Alt; a key twice; Windows key and 255.
            Same([Apply(0x11, 0x1D, 0), Apply(0x11, 0x1D, 2), Apply(0x11, 0x1D, 1), Apply(0x11, 0x1D, 3)], "+Ctrl . . -Ctrl", "Ctrl");
            Same([Apply(0x10, 0x36, 0), Apply(0x10, 0x2A, 0), Apply(0x10, 0x36, 1), Apply(0x10, 0x2A, 1)], "+Shift . . -Shift", "Shift");
            Same([Apply(0x12, 0x38, 2), Apply(0x12, 0x38, 3)], "+Alt -Alt", "Alt");
            Same([Apply(0x4B, 0x25, 0), Apply(0x4B, 0x25, 0), Apply(0x4B, 0x25, 1), Apply(0x4B, 0x25, 1)], "+K . -K .", "K");
            Same([Apply(0x5B, 0x5B, 2), Apply(255, 0, 0), Apply(0, 0, 0)], ". . .", "not keys");
            Apply(0x11, 0x1D, 0); Apply(0x4B, 0x25, 0); keyboard.Clear();
            require(!keyboard.Held(BindingKeys.Control) && !keyboard.Held(0x4B), "Still held after the session was locked.");
        });

        test("Bindings: buttons and hats of a controller, a switch left on presses nothing", () =>
        {
            var tracker = new DeviceTracker(new(Stick, "Stick", 40, 1)); var state = new byte[DeviceTracker.StateBytes];
            for (var hat = 0; hat < 4; hat++) BitConverter.TryWriteBytes(state.AsSpan(hat * 4), uint.MaxValue);
            IEnumerable<string> Update() => tracker.Update(state).Select(c => (c.Down ? "+" : "-") + c.Input.ToString().Replace("Stick: ", "").Replace(' ', '_'));
            state[16 + 39] = 0x80; Same(Update(), "", "a switch already on");
            Same(tracker.Held().Select(h => h.ToString()), "Stick: button 40", "held from the start");
            state[16] = 0x80; Same(Update(), "+button_1", "button 1");
            state[16] = 0; state[16 + 50] = 0x80; Same(Update(), "-button_1", "a button the device does not have");
            BitConverter.TryWriteBytes(state, 4500u); Same(Update(), "+hat_1_up +hat_1_right", "a diagonal");
            BitConverter.TryWriteBytes(state, 9000u); Same(Update(), "-hat_1_up", "right");
            BitConverter.TryWriteBytes(state, 0xFFFFu); Same(Update(), "-hat_1_right", "the centre of some drivers");
            BitConverter.TryWriteBytes(state.AsSpan(4), 0u); Same(Update(), "", "a hat the device does not have");
            tracker.Lost(); require(!tracker.Held().Any(), "Held after it was unplugged."); Same(Update(), "", "the first state after connecting again");
            require(DeviceTracker.Points(0, HatDirection.Up) && DeviceTracker.Points(35999, HatDirection.Up) && DeviceTracker.Points(18000, HatDirection.Down) && DeviceTracker.Points(27000, HatDirection.Left) && !DeviceTracker.Points(27000, HatDirection.Up), "Hat directions.");
        });

        test("Bindings: a press completes a combination only with everything else held, and the longer one wins", () =>
        {
            InputDevice[] devices = [new(Stick, "Stick", 32, 1), new(Throttle, "Throttle", 32, 1)];
            KeyBinding panel = new("diagnosticOverlayKey", [Button(Stick, 2)]), engine = new("engineToggleKey", [Button(Throttle, 4, "Throttle"), Button(Stick, 2)]), depth = new("depthBoostToggleKey", [Key(BindingKeys.Control), Button(Stick, 7)]), audio = new("audioToggleKey", [Key(BindingKeys.Control), Key(0x78)]);
            KeyBinding[] all = [panel, engine, depth, audio];
            string Completed(BindingInput pressed, int[] keys, BindingInput[] held, bool down = true) =>
                string.Join(" ", BindingMatcher.Completed(all, new(pressed, down), keys.Contains, held, devices).Select(b => b.Action));
            var b3 = Button(Stick, 2); var b5 = Button(Throttle, 4, "Throttle"); var b8 = Button(Stick, 7);
            require(Completed(b3, [], [b3]) == "diagnosticOverlayKey", "One button.");
            require(Completed(b3, [], [b3], down: false) == "", "Letting go completes nothing.");
            require(Completed(b3, [], [b5, b3]) == "engineToggleKey", "Two devices: only the longer combination.");
            require(Completed(b5, [], [b5, b3]) == "engineToggleKey", "In the other order.");
            require(Completed(b3, [BindingKeys.Shift], [b3]) == "diagnosticOverlayKey", "Buttons alone do not look at the keyboard.");
            require(Completed(b8, [], [b8]) == "" && Completed(b8, [BindingKeys.Control], [b8]) == "depthBoostToggleKey" && Completed(b8, [BindingKeys.Control, BindingKeys.Shift], [b8]) == "", "Exact modifiers with a button.");
            require(Completed(Key(0x78), [BindingKeys.Control, 0x78], []) == "audioToggleKey" && Completed(Key(0x78), [0x78], []) == "", "Keys.");
            require(Completed(Button(Throttle, 2, "Throttle"), [], []) == "", "The same button of another device.");
        });

        test("Bindings: a normal, a long and a double press of one button are told apart, and a button with one press never waits", () =>
        {
            InputDevice[] devices = [new(Stick, "Stick", 32, 1)];
            var b5 = Button(Stick, 4); var b3 = Button(Stick, 2);
            KeyBinding On(string action, KeyPress press, params BindingInput[] inputs) => new(action, inputs) { Press = press };
            KeyBinding normal = On("N", KeyPress.Normal, b5), longer = On("L", KeyPress.Long, b5), twice = On("D", KeyPress.Double, b5), with = On("C", KeyPress.Normal, b3, b5);
            // Steps: "+5" and "-5" at a time, looked at every 15 ms as the reader does. What fired, with when.
            string Play(KeyBinding[] all, string steps, PressTimes? times = null, int lostAt = int.MaxValue, int until = 3000)
            {
                var detector = new PressDetector(); var held = new List<BindingInput>(); var said = new List<string>(); detector.Use(all, times ?? PressTimes.Default);
                var changes = steps.Split(' ').Select(s => s.Split('@')).Select(s => (At: int.Parse(s[1]), Down: s[0][0] == '+', Input: s[0][1] == '5' ? b5 : b3)).ToArray();
                void Say(IReadOnlyList<FiredBinding> fired, int now) { foreach (var f in fired) said.Add(f.Binding.Action + (f.Held ? "" : "'") + "@" + now); }
                for (var now = 0; now <= until; now += 5)
                {
                    foreach (var c in changes.Where(c => c.At == now))
                    {
                        if (now > lostAt) continue;
                        if (c.Down) held.Add(c.Input); else held.Remove(c.Input);
                        InputChange change = new(c.Input, c.Down); Say(detector.Apply(change, BindingMatcher.Completed(all, change, _ => false, held, devices), now, devices), now);
                    }
                    if (now == lostAt) held.Clear();
                    if (now % 15 == 0) Say(detector.Look(now, b => BindingMatcher.Held(b, _ => false, held, devices)), now);
                }
                return string.Join(" ", said);
            }
            void Is(string got, string expected, string what) => require(got == expected, $"{what}: \"{got}\", not \"{expected}\"");
            Is(Play([normal], "+5@30 -5@900 +5@1000"), "N@30 N@1000", "A normal press alone, at once however long");
            Is(Play([normal, longer], "+5@30 -5@130"), "N'@130", "Beside a long one, when let go"); Is(Play([normal, longer], "+5@30 -5@1500"), "L@540", "Long: on time, still held, once");
            Is(Play([normal, longer], "+5@30 -5@530"), "L@530", "Let go just as it is due"); Is(Play([normal, longer], "+5@30 -5@525"), "N'@525", "Just before");
            Is(Play([longer], "+5@30 -5@130 +5@600 -5@1300"), "L@1110", "Long alone: a short press does nothing");
            Is(Play([normal, twice], "+5@30 -5@130"), "N'@435", "Beside a double one, when no second press came"); Is(Play([normal, twice], "+5@30 -5@130 +5@300 -5@400"), "D@300", "Double: as it goes down again, and no normal one");
            Is(Play([normal, twice], "+5@30 -5@130 +5@450 -5@500"), "N'@435 N'@810", "Too late: two normal ones"); Is(Play([normal, twice], "+5@30 -5@1500"), "N@540", "Held for long it is a normal one, without waiting for a second");
            Is(Play([twice], "+5@30 -5@130 +5@1000 -5@1900 +5@2000"), "", "Double alone: single presses, and one after a long one, do nothing");
            Is(Play([normal, longer, twice], "+5@30 -5@130 +5@1000 -5@1100 +5@1200 -5@1250 +5@2000"), "N'@435 D@1200 L@2505", "All three of one button");
            Is(Play([normal, twice], "+5@30 -5@80 +5@150 -5@200 +5@280 -5@330 +5@400"), "D@150 D@400", "Four quick presses are two double ones");
            Is(Play([normal, longer], "+5@30 -5@330 +5@1000 -5@1500", new(250, 300)), "L@285 L@1260", "Another time for the long press"); Is(Play([normal, twice], "+5@30 -5@130 +5@600", new(500, 600)), "D@600", "Another for the double one");
            // With button 3 it is another combination, whichever goes down first.
            Is(Play([normal, longer, with], "+5@30 +3@200 -3@900 -5@1000"), "C@200", "Button 5 was on its way to a long press"); Is(Play([normal, longer, with], "+3@30 +5@200 -5@900"), "C@200", "The other way round");
            Is(Play([normal, On("CL", KeyPress.Long, b5, b3), with], "+5@30 +3@200 -3@300 +3@600"), "N@30 C'@300 CL@1110", "A combination has its own long press, and does not make its button wait");
            // Unplugged while it is held: nothing. The reader stopped for a while: what was held then is forgotten.
            Is(Play([normal, longer], "+5@30 -5@1500", lostAt: 200), "", "Unplugged");
            var late = new PressDetector(); KeyBinding[] both = [normal, longer]; late.Use(both, PressTimes.Default); late.Look(0, _ => true); late.Apply(new(b5, true), both, 10, devices);
            require(late.Look(200, _ => true).Count == 0 && late.Look(900, _ => true).Count == 0 && late.Apply(new(b5, false), [], 910, devices).Count == 0, "Asleep in the middle of a press.");
            late.Apply(new(b5, true), both, 1000, devices); late.Use([normal, longer], PressTimes.Default); require(late.Apply(new(b5, false), [], 1100, devices).Count == 0, "Other combinations in the middle of a press.");
        });

        test("Bindings: While Held: a function that is on only while its button is held", () =>
        {
            InputDevice[] devices = [new(Stick, "Stick", 32, 1)]; var b5 = Button(Stick, 4); var b3 = Button(Stick, 2);
            KeyBinding hold = new("engineToggleKey", [b5]) { Press = KeyPress.Hold }, longer = new("audioToggleKey", [b5]) { Press = KeyPress.Long }, with = new("neuralToggleKey", [b3, b5]);
            string Said(IReadOnlyList<FiredBinding> fired) => string.Join(" ", fired.Select(f => f.Binding.Action[0] + (f.Held ? "+" : "-")));
            var detector = new PressDetector(); KeyBinding[] all = [hold, with]; var atOnce = new PressTimes(Hold: 0); detector.Use(all, atOnce);
            string Apply(BindingInput input, bool down, long now, params KeyBinding[] completed) => Said(detector.Apply(new(input, down), completed, now, devices));
            require(Apply(b5, true, 0, hold) == "e+" && Said(detector.Look(15, _ => true)) == "" && Said(detector.Look(2000, _ => true)) == "" && Apply(b5, false, 2100) == "e-" && Said(detector.Look(2115, _ => false)) == "", "On as it goes down, off as it is let go, once each.");
            require(Apply(b5, true, 3000, hold) == "e+" && Said(detector.Look(3015, _ => false)) == "e-" && Apply(b5, false, 3030) == "", "Unplugged: off.");
            require(Apply(b5, true, 4000, hold) == "e+" && Apply(b3, true, 4100, with) == "n+" && Apply(b3, false, 4200) == "" && Apply(b5, false, 4300) == "e-", "Another combination over it does not turn it off.");
            require(Apply(b5, true, 5000, longer, hold) == "e+" && Said(detector.Look(5600, _ => true)) == "" && Apply(b5, false, 5700) == "e-", "Alone on its button, whatever the file says.");
            Apply(b5, true, 6000, hold); detector.Use([hold with { }, with], atOnce); require(Said(detector.Look(6015, _ => true)) == "", "The same combinations read again."); detector.Use([with], atOnce); require(Said(detector.Look(6030, _ => true)) == "e-" && Apply(b5, false, 6100) == "", "Taken out while it is held: off.");
            // Its time: 200 ms unless changed.
            string Look(long at, bool still = true) => Said(detector.Look(at, _ => still)); detector.Use(all, PressTimes.Default); Look(7000);
            require(Apply(b5, true, 7000, hold) == "" && Look(7015) == "" && Look(7190) == "" && Apply(b5, false, 7195) == "" && Look(7300) == "", "Touched: nothing, on or off.");
            require(Apply(b5, true, 8000, hold) == "" && Look(8190) == "" && Look(8205) == "e+" && Look(8220) == "" && Apply(b5, false, 8300) == "e-", "Held for its time.");
            require(Apply(b5, true, 9000, hold) == "" && Apply(b3, true, 9100, with) == "n+" && Look(9300) == "" && Apply(b3, false, 9400) == "" && Apply(b5, false, 9500) == "", "A longer combination before its time takes its place.");
            require(Apply(b5, true, 10000, hold) == "" && Look(10900) == "e+" && Apply(b5, false, 11000) == "e-", "The PC was busy and it is still held: on."); require(Apply(b5, true, 12000, hold) == "" && Apply(b5, false, 12900) == "" && Look(12915) == "", "Let go meanwhile: nothing.");
            require(Apply(b5, true, 13000, hold) == "" && Look(13050, false) == "" && Look(13300) == "", "Unplugged before its time."); Apply(b5, true, 14000, hold); detector.Use([with], PressTimes.Default); require(Look(14300) == "", "Taken out before its time.");

            // A controller that sends pulses while the button is held: 20 ms down and 60 up, pauses of less than 100 ms counted as held.
            detector = new(); detector.Use(all, new(Hold: 0, Gap: 100)); var heard = "";
            for (var at = 20000; at < 21000; at += 80) { heard += Apply(b5, true, at, hold) + Look(at + 10) + Apply(b5, false, at + 20) + Look(at + 35, false) + Look(at + 70, false); }
            require(heard == "e+" && Look(21055, false) == "" && Look(21085, false) == "e-" && Look(21100, false) == "" && Apply(b5, true, 21200, hold) == "e+" && Apply(b5, false, 21300) == "" && Look(21415, false) == "e-", "Pulses: on once, off once, 100 ms after the last: " + heard);
            require(Apply(b5, true, 22000, hold) == "e+" && Apply(b5, false, 22020) == "" && Apply(b5, true, 22200, hold) == "e- e+" && Apply(b5, false, 22210) == "" && Look(22330, false) == "e-", "A longer pause: let go and held again.");
            detector = new(); detector.Use(all, new(Hold: 200, Gap: 100)); require(Apply(b5, true, 0, hold) == "" && Apply(b5, false, 150) == "" && Look(210, false) == "" && Look(260, false) == "" && Look(400, false) == "", "Touched: not on in the pause after it.");
            Apply(b5, true, 1000, hold); Apply(b5, false, 1020); Apply(b5, true, 1080, hold); Apply(b5, false, 1100); Apply(b5, true, 1160, hold); require(Look(1170) == "" && Apply(b5, false, 1180) == "" && Look(1215, false) == "" && Apply(b5, true, 1240, hold) == "" && Look(1245) == "e+" && Look(1255) == "", "Its time counts from the first pulse.");

            // The module: how it stands, one switch every 300 ms, and how long it takes to answer.
            long now = 0; bool? on = false; var count = 0; var last = -1000L; var delay = 0; var refuses = false; var due = new List<long>(); var pressed = new List<long>(); var gaveUp = 0; var front = true; var taken = BridgePress.Pressed;
            HeldActions? held = null;
            held = new(_ => new(on, count), _ => { pressed.Add(now); if (!refuses && taken == BridgePress.Pressed && now - last >= 300) { last = now; due.Add(now + delay); } return taken; }, _ => gaveUp++, () => front, () => now);
            void Run(long until) { for (; now < until; now += 5) { if (due.RemoveAll(d => d <= now) > 0) { if (on is { } was) on = !was; count++; } if (now % 10000 % 15 == 0) held.Poll(); } }
            void Start(bool? state, int answers = 0) { held.Clear(); due.Clear(); pressed.Clear(); gaveUp = 0; refuses = false; taken = BridgePress.Pressed; on = state; delay = answers; now += 10000 - now % 10000; last = now - 1000; }
            string Times() => string.Join(" ", pressed.Select(p => p % 10000));
            Start(false); var from = now; held.Set(hold, true); Run(from + 1000); require(on == true && Times() == "0", "On: " + Times()); held.Set(hold, false); Run(from + 2000); require(on == false && Times() == "0 1005" && !held.Poll(), "Off: " + Times());
            Start(false); from = now; held.Set(hold, true); Run(from + 60); held.Set(hold, false); Run(from + 1000); require(on == false && Times() == "0 360", "A tap ends off: " + Times());
            Start(true); from = now; held.Set(hold, true); Run(from + 500); require(on == true && Times() == "", "On already: not switched."); held.Set(hold, false); Run(from + 1500); require(on == false && pressed.Count == 1, "Off when let go.");
            Start(false, 1200); from = now; held.Set(hold, true); Run(from + 100); held.Set(hold, false); Run(from + 5000); require(on == false && pressed.Count == 2 && pressed[1] - from >= 1200, "Let go before a slow answer: " + Times());
            Start(false); from = now; held.Set(hold, true); Run(from + 400); held.Set(hold, false); held.Set(hold, true); Run(from + 1500); require(on == true && Times() == "0", "Let go and held again at once.");
            Start(false); refuses = true; from = now; held.Set(hold, true); Run(from + 3100); refuses = false; Run(from + 7000); require(on == true && gaveUp == 0, "Refused at first, it asks again: " + Times());
            Start(false); refuses = true; from = now; held.Set(hold, true); Run(from + 30000); require(pressed.Count == HeldActions.MostTries && gaveUp == 1 && !held.Poll(), "Not for ever: " + Times()); refuses = false; held.Set(hold, false); Run(from + 31000); require(on == false && pressed.Count == HeldActions.MostTries, "Off as it is: nothing to press.");
            // Let go with another window in front: one press, then none until DCS is back.
            Start(true); refuses = true; front = false; from = now; held.Set(hold, false); Run(from + 60000); require(on == true && pressed.Count == 1 && gaveUp == 0 && held.Poll(), "Waits for DCS: " + Times()); refuses = false; front = true; Run(from + 60100); require(on == false && pressed.Count == 2, "Off once DCS is back: " + Times());
            Start(true); refuses = true; from = now; held.Set(hold, false); Run(from + 20000); refuses = false; Run(from + 24000); require(on == false && gaveUp == 0, "Busy for twenty seconds: still turned off.");
            // Nobody says how it stands: one press for each.
            Start(null); from = now; held.Set(hold, true); Run(from + 1000); held.Set(hold, false); Run(from + 2000); require(Times() == "0 1005", "Unknown: " + Times());
            Start(null); from = now; held.Set(hold, true); Run(from + 50); held.Set(hold, false); Run(from + 1000); require(Times() == "0 360", "Unknown, a tap: " + Times());
            Start(null); taken = BridgePress.NotTaken; from = now; held.Set(hold, true); Run(from + 30); held.Set(hold, false); Run(from + 1000); require(pressed.Count == 1, "The first was not taken: no second.");
            // Another DCS: what was held in the one before is forgotten.
            Start(false); held.Set(hold, true); held.Clear(); Run(now + 500); require(pressed.Count == 0, "Another DCS.");

            var path = Path.Combine(root, "bindings-hold.json"); var file = BindingsFile.Empty.With("engineToggleKey", [b5], null, KeyPress.Hold); file.Save(path);
            require(BindingsFile.Load(path).Bindings is [{ Press: KeyPress.Hold }] && file.Bindings[0].ToString() == "Stick: button 5 (While Held)", File.ReadAllText(path));
            foreach (var action in BridgeAction.All) require(KeyBinding.PressProblem(action.Id, KeyPress.Hold) is null == action.Id is not ("frameGenModeKey" or "colorModeKey") && KeyBinding.PressProblem(action.Id, KeyPress.Long) is null, action.Id);
            BindingsFile.Empty.With("colorModeKey", [b5], null, KeyPress.Hold).Save(path); var refused = false; try { BindingsFile.Load(path); } catch (InvalidDataException) { refused = true; } require(refused, "Color mode while held.");
            file.WithTime(KeyPress.Hold, 0).Save(path); require(BindingsFile.Load(path).Times == new PressTimes(Hold: 0) && PressTimes.Default.Of(KeyPress.Hold) == 200, "At once: " + File.ReadAllText(path)); file.WithTime(KeyPress.Hold, 200, 120).Save(path); require(BindingsFile.Load(path).Times == new PressTimes(Gap: 120) && BindingsFile.Load(path).WithTime(KeyPress.Hold, 300).Times.Gap == 120 && BindingsFile.Load(path).WithTime(KeyPress.Hold, 200, 0).PressTimes is null && new PressTimes(Gap: 501).Problem is not null, "The pause between pulses: " + File.ReadAllText(path)); File.WriteAllText(path, File.ReadAllText(path).Replace("\"hold\": 0", "\"double\": 300").Replace("\"double\": 300,\n    \"double\": 300", "\"double\": 300")); require(BindingsFile.Load(path).Times.Hold == 200, "A file from before it."); refused = false; try { file.WithTime(KeyPress.Hold, 1001); } catch (InvalidOperationException) { refused = true; } require(refused, "Too long.");
        });

        test("Bindings: the press and its times are kept in the file, which without them is as before", () =>
        {
            var path = Path.Combine(root, "bindings-press.json"); BindingInput[] five = [Button(Stick, 4)];
            var plain = BindingsFile.Empty.With("engineToggleKey", five); plain.Save(path); var before = File.ReadAllText(path); require(!before.Contains("press", StringComparison.OrdinalIgnoreCase), "Written for a normal press: " + before);
            require(BindingsFile.Load(path) is { Times: { Long: 500, Double: 300 }, Bindings: [{ Press: KeyPress.Normal }] }, "The times it has out of the box.");
            var file = plain.With("audioToggleKey", five, null, KeyPress.Long).With("neuralToggleKey", five, null, KeyPress.Double).WithTime(KeyPress.Long, 800); file.Save(path); var read = BindingsFile.Load(path); var good = File.ReadAllText(path);
            require(read.Bindings.Select(b => b.Press).SequenceEqual([KeyPress.Normal, KeyPress.Long, KeyPress.Double]) && read.Times == new PressTimes(800, 300) && read.Times.Of(KeyPress.Double) == 300 && read.Times.Of(KeyPress.Normal) == 0, good);
            require(read.WithTime(KeyPress.Long, 500).PressTimes is null && read.With("audioToggleKey", null).Times.Long == 800, "Its own times again are not written; a removed combination leaves them.");
            require(read.Bindings[1].ToString() == "Stick: button 5 (long press)" && read.Bindings[1].Bridge.Code == "135:0", "Its name and its bridge key.");
            foreach (var (press, time) in new[] { (KeyPress.Long, 199), (KeyPress.Long, 2001), (KeyPress.Double, 99), (KeyPress.Double, 1001) }) { var refused = false; try { file.WithTime(press, time); } catch (InvalidOperationException) { refused = true; } require(refused, $"{press} {time}"); }
            foreach (var bad in new[] { good.Replace("\"Long\"", "\"Longer\""), good.Replace("\"Long\"", "1"), good.Replace("800", "5000"), good.Replace("800", "\"x\"") }) { require(bad != good, "Nothing to refuse."); File.WriteAllText(path, bad); var said = false; try { BindingsFile.Load(path); } catch (InvalidDataException) { said = true; } require(said, "Read without a word: " + bad); }
        });

        test("Bindings: a device with a new GUID is found by its name, never while the old one is connected", () =>
        {
            const string moved = "{33333333-0000-0000-0000-000000000000}"; var wanted = Button(Stick, 2);
            require(BindingMatcher.Is(wanted, Button(moved, 2), [new(moved, "Stick", 32, 1)]), "Not found after a change of USB port.");
            require(!BindingMatcher.Is(wanted, Button(moved, 2), [new(moved, "Stick", 32, 1), new(Stick, "Stick", 32, 1)]), "The twin of a connected stick was taken for it.");
            require(!BindingMatcher.Is(wanted, Button(moved, 2, "Other"), [new(moved, "Other", 32, 1)]) && !BindingMatcher.Is(wanted, Button(moved, 3), []), "Another device or button.");
        });

        test("Bindings: recording ends at the first release, holds five at most and Esc alone cancels", () =>
        {
            var capture = new BindingCapture();
            require(!capture.Apply(new(Key(0x0D), false)) && !capture.Done, "The release of Enter from the menu ended it.");
            for (var i = 0; i < 6; i++) capture.Apply(new(Button(Stick, i), true));
            require(capture.Inputs.Count == 5 && !capture.Apply(new(Button(Stick, 5), false)) && capture.Apply(new(Button(Stick, 1), false)) && capture.Done, "Five inputs, ended by one of them.");
            var cancel = new BindingCapture(); require(cancel.Apply(new(Key(0x1B), true)) && cancel.Cancelled, "Esc cancels.");
            var with = new BindingCapture(); with.Apply(new(Button(Stick, 0), true)); with.Apply(new(Key(0x1B), true)); require(!with.Cancelled && with.Inputs.Count == 2, "Esc after another input is part of it.");
        });

        test("Bindings: the bridge key carries the combination's modifiers and typing never is a combination", () =>
        {
            require(BridgeAction.All.Select(a => a.BridgeKey).SequenceEqual(Enumerable.Range(0x7F, 9)) && BridgeAction.All.All(a => typeof(VrProfile).GetProperty(char.ToUpperInvariant(a.Id[0]) + a.Id[1..])?.PropertyType == typeof(string)), "Every action is an in-flight key of the profile, F16 to F24.");
            require(new KeyBinding("engineToggleKey", [Button(Stick, 1)]).Bridge.Code == "129:0" && new KeyBinding("engineToggleKey", [Key(BindingKeys.Shift), Key(BindingKeys.Control), Button(Stick, 1)]).Bridge.ToString() == "Ctrl+Shift+F18", "Bridge key.");
            foreach (var action in BridgeAction.All) require(NeuralHotkeys.TryParse(new KeyBinding(action.Id, [Button(Stick, 1)]).Bridge.Code, out var key) && NeuralHotkeys.Problem(key) is null, "DCS Control refuses the bridge key of " + action.Id);
            BindingInput[][] refused = [[], [Key(0x4B)], [Key(BindingKeys.Control)], [Key(BindingKeys.Control), Key(BindingKeys.Alt)], [Key(BindingKeys.Alt), Key(0x73)], [Key(0x81)], [Key(0x7F), Button(Stick, 1)], [new BindingInput()], [Button(Stick, 128)], [Button("", 1)], [Button(Stick, 1) with { Key = 65 }], [.. Enumerable.Range(0, 6).Select(i => Button(Stick, i))]];
            for (var i = 0; i < refused.Length; i++) require(KeyBinding.Problem(refused[i]) is not null, $"Accepted: case {i}");
            BindingInput[][] taken = [[Button(Stick, 1)], [Key(BindingKeys.Control), Button(Stick, 1)], [Key(0x4B), Button(Stick, 1)], [Key(BindingKeys.Control), Key(0x4B)], [Key(0x78)], [BindingInput.OfHat(Stick, "Stick", 0, HatDirection.Down)]];
            for (var i = 0; i < taken.Length; i++) require(KeyBinding.Problem(taken[i]) is null, $"Refused: case {i}, {KeyBinding.Problem(taken[i])}");
        });

        test("Bindings: the file is read back as written, and a wrong one says so", () =>
        {
            var path = Path.Combine(root, "bindings.json");
            require(BindingsFile.Load(path).Bindings.Count == 0, "No file: no combinations.");
            var file = BindingsFile.Empty.With("engineToggleKey", [Key(BindingKeys.Control), Button(Stick, 0)]).With("audioToggleKey", [BindingInput.OfHat(Throttle, "Acelerador ñ", 1, HatDirection.Left)]).With("engineToggleKey", [Button(Stick, 6)]);
            file.Save(path); var read = BindingsFile.Load(path);
            require(read.Bindings.Count == 2 && read.Bindings.Zip(file.Bindings).All(p => p.First.Action == p.Second.Action && p.First.Inputs.SequenceEqual(p.Second.Inputs)), "Not the same: " + File.ReadAllText(path));
            require(file.With("engineToggleKey", null).Bindings.Count == 1, "Removing one.");
            var good = File.ReadAllText(path);
            foreach (var bad in new[] { "{", "null", "{}", good.Replace("audioToggleKey", "somethingElse"), good.Replace("\"schemaVersion\": 1", "\"schemaVersion\": 2"), good.Replace("\"button\": 6", "\"button\": 600"), good.Replace("\"Left\"", "7") })
            {
                File.WriteAllText(path, bad); var said = false;
                try { BindingsFile.Load(path); } catch (InvalidDataException) { said = true; }
                require(said, "Read without a word: " + bad);
            }
        });

        test("Bindings: the bridge key is held long enough with its modifiers, and what the pilot holds stays held", () =>
        {
            var keys = new FakeKeyboard(); var held = new HashSet<int>(); using var sender = new BridgeKeySender(held.Contains, keys);
            require(sender.Press(new(0x81, 0)) == BridgePress.Pressed && keys.Time == 250, "A plain press takes " + keys.Time); Same(keys.Sent, "+81 -81", "plain");
            // Ctrl held by the pilot all along: never touched.
            keys.Sent.Clear(); keys.Down.Add(BindingKeys.Control); held.Add(BindingKeys.Control);
            require(sender.Press(new(0x81, 1)) == BridgePress.Pressed, "With Ctrl."); Same(keys.Sent, "+81 -81", "Ctrl held");
            // Let go soon, as pilots do: only then the key is pressed, with the sender's own Ctrl.
            void LetGoAt(int time) { keys.Sent.Clear(); keys.Time = 0; keys.Down.Add(BindingKeys.Control); held.Add(BindingKeys.Control); keys.At = t => { if (t == time) { keys.Down.Remove(BindingKeys.Control); held.Clear(); } }; }
            LetGoAt(50); require(sender.Press(new(0x81, 1)) == BridgePress.Pressed, "Ctrl let go."); Same(keys.Sent, "+11 +81 -81 -11", "Ctrl let go soon");
            // Held for long and let go in the middle of the press: held on until every module has seen the key, or the end of it.
            LetGoAt(430); require(sender.Press(new(0x81, 1)) == BridgePress.Pressed, "Ctrl let go early in the press."); Same(keys.Sent, "+81 +11 -11 -81", "early in the press");
            LetGoAt(500); require(sender.Press(new(0x81, 1)) == BridgePress.Pressed, "Ctrl let go late in the press."); Same(keys.Sent, "+81 -81", "late in the press");
            // A module that looks every 50 ms, whenever it starts and whenever Ctrl is let go, sees one press.
            foreach (var letGo in Enumerable.Range(1, 80).Select(i => i * 10).Where(t => t is <= 400 or > 470))
                for (var phase = 0; phase < 50; phase += 10)
                {
                    LetGoAt(letGo); int presses = 0, next = phase; var was = false; var release = keys.At!;
                    keys.At = t => { release(t); for (; next <= t; next += 50) { var now = keys.Down.Contains(0x81) && keys.Down.Contains(BindingKeys.Control); if (now && !was) presses++; was = now; } };
                    require(sender.Press(new(0x81, 1)) == BridgePress.Pressed && presses == 1, $"Ctrl let go at {letGo} ms, looked at from {phase} ms: {presses} presses.");
                }
            keys.Down.Clear(); held.Clear();
            // Another modifier: waited for, then given up.
            keys.Sent.Clear(); keys.Time = 0; keys.Down.Add(BindingKeys.Shift); keys.At = t => { if (t == 300) keys.Down.Remove(BindingKeys.Shift); };
            require(sender.Press(new(0x81, 0)) == BridgePress.Pressed, "Shift let go in time."); Same(keys.Sent, "+81 -81", "after Shift");
            keys.Sent.Clear(); keys.Time = 0; keys.Down.Add(BindingKeys.Shift); keys.At = null;
            require(sender.Press(new(0x81, 0)) == BridgePress.OtherModifierHeld && keys.Sent.Count == 0, "Pressed with Shift held.");
            keys.Down.Clear(); keys.Refuses = true; require(sender.Press(new(0x81, 0)) == BridgePress.NotTaken, "Refused by Windows.");
            // Closed in the middle of a press: let go, and nothing after it.
            keys.Refuses = false; keys.Sent.Clear(); keys.Time = 0; keys.At = t => { if (t == 50) sender.Dispose(); };
            require(sender.Press(new(0x81, 5)) == BridgePress.NotTaken && keys.Down.Count == 0, "Held after closing: " + string.Join(" ", keys.Sent));
        });

        test("Bindings: an action is pressed inside DCS only when its module listens, once, and the layout is the module's", () =>
        {
            // The module's header is the other half of the contract.
            var header = File.ReadAllText(Path.Combine(repository, "native/dcsqvcull/src/dcsvr_flight_keys.h"));
            foreach (Match m in Regex.Matches(header, @"= (\d+),[ \t]*// (\w+)")) require(FlightKeys.IndexOf(m.Groups[2].Value) == int.Parse(m.Groups[1].Value), m.Value);
            require(Regex.Matches(header, @"= (\d+),[ \t]*// (\w+)").Count == BridgeAction.All.Count && FlightKeys.IndexOf("nothing") == -1, "Every action has its place.");
            foreach (var part in new[] { $"kMagic = 0x{FlightKeys.Magic:X}", $"kVersion = {FlightKeys.Version};", $"kActions = {FlightKeys.Actions};", $"kStaleMs = {FlightKeys.StaleMilliseconds};", $"sizeof(Block) == {FlightKeys.Size}", $"presses) == {FlightKeys.Presses}", $"pressedAt) == {FlightKeys.PressedAt}", $"listening) == {FlightKeys.Listening}", $"taken) == {FlightKeys.Taken}", $"state) == {FlightKeys.State}", "kOff = 0,", "kOn = 1,", "kColorFix = 1,", "kColorEnhanced = 2,", "kFgNative = 0,", "kFgAuto = 1,", "kFg2x = 2,", "kFg3x = 3,", "DcsControl.FlightKeys.%lu" }) require(header.Contains(part), "The header differs: " + part);
            require(FlightKeys.NameOf(42) == @"Local\DcsControl.FlightKeys.42", "Name.");

            var path = Path.Combine(root, "flight-keys.bin"); File.WriteAllBytes(path, new byte[FlightKeys.Size]);
            // Both sides have it open at once, which Windows allows only when each says so.
            MemoryMappedFile Shared() => MemoryMappedFile.CreateFromFile(new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite), null, 0, MemoryMappedFileAccess.ReadWrite, HandleInheritability.None, false);
            using var other = Shared(); using var module = other.CreateViewAccessor(0, FlightKeys.Size);
            var time = 0; Action? look = null; int engine = 4 * FlightKeys.IndexOf("engineToggleKey");
            using var keys = FlightKeys.Of(Shared(), ms => { time += ms; look?.Invoke(); })!;
            require(module.ReadUInt32(0) == FlightKeys.Magic && module.ReadUInt32(4) == FlightKeys.Version && module.ReadUInt32(8) == FlightKeys.Size, "Made by the reader.");
            require(keys.Press("engineToggleKey") is null && module.ReadInt32(FlightKeys.Presses + engine) == 0 && time == 0, "Nobody listens: nothing is written, the bridge key follows.");
            module.Write(FlightKeys.Listening + engine, 1); module.Write(FlightKeys.Presses + engine, int.MaxValue); module.Write(FlightKeys.Taken + engine, int.MaxValue);
            look = () => { if (time >= 50) module.Write(FlightKeys.Taken + engine, module.ReadInt32(FlightKeys.Presses + engine)); };
            require(keys.Press("engineToggleKey") == BridgePress.Pressed && module.ReadInt32(FlightKeys.Presses + engine) == int.MinValue && time == 50, "Taken at the module's next look, " + time);
            require(Math.Abs(unchecked(Environment.TickCount - module.ReadInt32(FlightKeys.PressedAt + engine))) < 5000, "When it was pressed.");
            require(keys.Press("colorModeKey") is null, "Another action of the same module.");
            require(keys.SwitchOf("engineToggleKey") == new KeySwitch(0, -1) && keys.SwitchOf("nothing") == new KeySwitch(0, -1), "No switch yet."); module.Write(FlightKeys.State + engine, 0xFFFF0102u);
            require(keys.SwitchOf("engineToggleKey") == new KeySwitch(0xFFFF, 0) && keys.SwitchOf("colorModeKey") == new KeySwitch(0, -1), "The last switch, not the state now.");
            require(keys.Now("engineToggleKey") == 1 && keys.Now("colorModeKey") is null && keys.Now("nothing") is null, "How it stands now; nobody listens."); module.Write(FlightKeys.State + engine, 0xFFFF0100u); require(keys.Now("engineToggleKey") == -1, "Not told.");
            look = null; time = 0; require(keys.Press("engineToggleKey") == BridgePress.NotTaken && time > FlightKeys.StaleMilliseconds, "A module that does not answer: said so, and never a second press by keyboard.");
            module.Write(4, FlightKeys.Version + 1); require(FlightKeys.Of(Shared()) is null, "A block of another version.");
            // By name, as in flight: a process id no DCS has.
            if (!OperatingSystem.IsWindows()) return;
            using var named = FlightKeys.Open(-7)!; using var found = MemoryMappedFile.OpenExisting(FlightKeys.NameOf(-7)); using var seen = found.CreateViewAccessor(0, FlightKeys.Size);
            require(seen.ReadUInt32(0) == FlightKeys.Magic && named.Press("engineToggleKey") is null, "The block by its name.");
            seen.Write(FlightKeys.Listening + engine, 2); var answers = new Thread(() => { while (seen.ReadInt32(FlightKeys.Presses + engine) == 0) Thread.Sleep(5); seen.Write(FlightKeys.Taken + engine, 1); }) { IsBackground = true }; answers.Start();
            require(named.Press("engineToggleKey") == BridgePress.Pressed, "Pressed by name."); answers.Join();
        });

        test("Bindings: a profile uses the combinations whose bridge key it holds, and its launch starts the reader for them", () =>
        {
            var state = Path.Combine(root, "bindings-state"); var cli = Directory.CreateDirectory(Path.Combine(root, "bindings-cli")).FullName;
            var file = BindingsFile.Empty.With("engineToggleKey", [Key(BindingKeys.Control), Button(Stick, 0)]).With("audioToggleKey", [Button(Stick, 1)]);
            string Active(VrProfile p) => string.Join(",", file.ActiveIn(p).Select(b => b.Action));
            require(Active(new()) == "" && Active(new() { EngineToggleKey = "129:0" }) == "" && Active(new() { AudioToggleKey = "129:1" }) == "", "Another key, or without its modifier.");
            require(Active(new() { EngineToggleKey = "129:1" }) == "engineToggleKey" && Active(new() { EngineToggleKey = "129:1", AudioToggleKey = "135:0" }) == "engineToggleKey,audioToggleKey", "The bridge key with its modifier.");
            foreach (var action in BridgeAction.All)
            {
                var profile = new VrProfile(); typeof(VrProfile).GetProperty(char.ToUpperInvariant(action.Id[0]) + action.Id[1..])!.SetValue(profile, "200:0");
                require(action.Key(profile) == "200:0", action.Id + " reads another key.");
            }
            var uses = new VrProfile { EngineToggleKey = "129:1" };
            require(BindingsRuntime.BuildStart(state, uses, 42, "C:\\DCS.exe", cli) is null, "No file.");
            file.Save(BindingsFile.PathIn(state)); require(BindingsRuntime.BuildStart(state, uses, 42, "C:\\DCS.exe", cli) is null, "No command line program.");
            File.WriteAllText(Path.Combine(cli, "DcsVr.Cli.exe"), ""); require(BindingsRuntime.BuildStart(state, new(), 42, null, cli) is null, "No combination in use.");
            var start = BindingsRuntime.BuildStart(state, uses, 42, "C:\\DCS.exe", cli)!;
            require(start is { CreateNoWindow: true, UseShellExecute: false } && start.ArgumentList.SequenceEqual(["bindings", "--state", state, "--dcs-pid", "42", "--dcs-exe", "C:\\DCS.exe"]), string.Join(' ', start.ArgumentList));
            require(KeyBinding.Problem([Button(Stick, 1), Button(Stick, 1)]) is not null, "The same button twice.");
        });

        test("Bindings: a change waits for the next apply, and DCS is flown with the applied ones until then", () =>
        {
            var state = Path.Combine(root, "bindings-applied"); var uses = new VrProfile { EngineToggleKey = "129:0" };
            string Applied() => string.Join(",", BindingsFile.LoadApplied(state).ActiveIn(uses).Select(b => b.ToString()));
            BindingsFile.Apply(state); require(!Directory.Exists(BindingsFile.FolderIn(state)) && Applied() == "", "Nothing without a combination.");
            // No applied file yet: what is saved counts as applied, and the first change keeps it so.
            BindingsFile.Empty.With("engineToggleKey", [Button(Stick, 0)]).Save(BindingsFile.PathIn(state)); require(Applied() == "Stick: button 1", Applied());
            BindingsFile.Change(state, BindingsFile.Load(BindingsFile.PathIn(state)).With("engineToggleKey", [Button(Stick, 4)])); require(Applied() == "Stick: button 1", "Waits: " + Applied());
            BindingsFile.Change(state, BindingsFile.Load(BindingsFile.PathIn(state)).With("engineToggleKey", [Button(Stick, 5)])); require(Applied() == "Stick: button 1", "Still: " + Applied());
            BindingsFile.Apply(state); require(Applied() == "Stick: button 6", "Applied: " + Applied());
            BindingsFile.Change(state, BindingsFile.Empty); require(Applied() == "Stick: button 6", "Removed, not applied yet."); BindingsFile.Apply(state); require(Applied() == "", "Removed.");
        });

        test("Bindings: the reader follows DCS's own restart, never a server, another DCS or the one that ended", () =>
        {
            var at = new DateTime(2026, 1, 1); DcsCandidate Dcs(int pid, int second, string? path = "C:\\DCS\\DCS.exe", bool server = false) => new(pid, at.AddSeconds(second), path, server);
            require(BindingsRuntime.Follow([], 1, null) is null && BindingsRuntime.Follow([Dcs(1, 0)], 1, null) is null && BindingsRuntime.Follow([Dcs(2, 1, server: true)], 1, null) is null, "None of these.");
            require(BindingsRuntime.Follow([Dcs(2, 1, "D:\\DCS.exe"), Dcs(3, 0, null)], 1, "C:\\DCS\\DCS.exe") is null, "Another DCS.");
            require(BindingsRuntime.Follow([Dcs(1, 0), Dcs(2, 5), Dcs(3, 9), Dcs(4, 10, "D:\\DCS.exe")], 1, "c:\\dcs\\dcs.exe") == 3, "The newest one from there.");
        });

        test("Bindings: sounds are kept with their combination, only those there are, and the pilot's own are copied", () =>
        {
            var state = Path.Combine(root, "bindings-sounds"); var path = BindingsFile.PathIn(state);
            bool Refused(Action step) { try { step(); return false; } catch (InvalidDataException) { return true; } }
            foreach (var tone in BindingTone.All) require(BindingSounds.Problem(tone.Wave()) is null && tone.Wave().Length > 5000, tone.Id);
            var mine = Path.Combine(Directory.CreateDirectory(Path.Combine(root, "my-sounds")).FullName, "Master caution.wav"); File.WriteAllBytes(mine, BindingTone.All[0].Wave());
            require(BindingSounds.Import(state, mine) == "file:Master caution.wav" && BindingSounds.Import(state, mine) == "file:Master caution.wav", "The same file is one copy.");
            File.WriteAllBytes(mine, BindingTone.All[1].Wave()); require(BindingSounds.Import(state, mine) == "file:Master caution (2).wav" && BindingSounds.Files(state).Count == 2, "Another file of that name.");
            var bytes = BindingTone.All[0].Wave(); bytes[20] = 0x55; File.WriteAllBytes(mine, bytes); require(Refused(() => BindingSounds.Import(state, mine)), "MP3 inside a WAV.");
            foreach (var bad in new byte[][] { [], "ID3 not a wave at all"u8.ToArray(), BindingTone.All[0].Wave()[..40] }) { File.WriteAllBytes(mine, bad); require(Refused(() => BindingSounds.Import(state, mine)), "Not a sound."); }
            require(Refused(() => BindingSounds.Import(state, mine + ".gone")) && BindingSounds.Files(state).Count == 2, "Nothing else was copied.");
            var on = new Dictionary<string, string> { ["on"] = "rising", ["off"] = "file:Master caution.wav" };
            BindingsFile.Empty.With("engineToggleKey", [Button(Stick, 0)], on).With("audioToggleKey", [Button(Stick, 1)], new Dictionary<string, string>()).Save(path);
            var saved = File.ReadAllText(path); var loaded = BindingsFile.Load(path);
            require(loaded.Bindings[0].Sounds is { Count: 2 } s && s["off"] == "file:Master caution.wav" && loaded.Bindings[1].Sounds is null && saved.Split("\"sounds\"").Length == 2, "Written only when there are any.");
            foreach (var bad in new[] { "loud", "file:..\\..\\x.wav", "file:C:x.wav", "file:x.mp3", "file:" }) require(KeyBinding.SoundProblem("engineToggleKey", new Dictionary<string, string> { ["on"] = bad }) is not null, bad);
            require(KeyBinding.SoundProblem("diagnosticOverlayKey", on) is null && KeyBinding.SoundProblem("frameGenModeKey", on) is not null && KeyBinding.SoundProblem("diagnosticOverlayKey", new Dictionary<string, string> { ["pressed"] = "chime" }) is not null, "The states of each.");
            // They belong to the action: kept while it has no combination, unless they are taken out.
            string Kept(BindingsFile file) => string.Join(" ", file.KeptSounds?.Select(k => k.Key + ":" + string.Join(",", k.Value.Select(v => v.Key + "=" + v.Value))) ?? []);
            var without = loaded.With("engineToggleKey", null).With("audioToggleKey", null); without.Save(path);
            require(Kept(BindingsFile.Load(path)) == "engineToggleKey:on=rising,off=file:Master caution.wav" && BindingsFile.Load(path).Bindings.Count == 0, "Kept: " + Kept(without));
            require(Kept(without.With("engineToggleKey", null)) == Kept(without) && without.With("engineToggleKey", null, new Dictionary<string, string>()).KeptSounds is null, "Forgotten only when told.");
            require(without.With("engineToggleKey", [Button(Stick, 3)], on) is { KeptSounds: null, Bindings: [{ Sounds.Count: 2 }] } && loaded.With("engineToggleKey", null, new Dictionary<string, string>()).KeptSounds is null, "With a combination they are its own.");
            var keeps = File.ReadAllText(path); require(!saved.Contains("keptSounds") && keeps.Contains("keptSounds"), "Written only when there are any.");
            foreach (var bad in new[] { keeps.Replace("rising", "loud"), keeps.Replace("engineToggleKey", "somethingElse") }) { File.WriteAllText(path, bad); require(Refused(() => BindingsFile.Load(path)), "Kept sounds that are none."); }
            File.WriteAllText(path, saved.Replace("rising", "loud")); require(Refused(() => BindingsFile.Load(path)), "An unknown sound.");
        });

        test("Bindings: a sound for a state plays only when the module says its key made that change, once", () =>
        {
            var now = 0L; var played = new List<string>(); var told = new List<string>(); var module = new Dictionary<string, KeySwitch>(); var there = true;
            using var feedback = new SoundFeedback(a => there ? module.GetValueOrDefault(a, new(0, -1)) : null, (b, s) => told.Add(b.Action + ":" + s.Id), played.Add, () => now, start: false);
            void Switch(string action, int state) => module[action] = new((module.GetValueOrDefault(action).Count + 1) & 0xFFFF, state);
            KeyBinding Binding(string action, params string[] slots) => new(action, [Button(Stick, 0)], slots.Length == 0 ? null : slots.ToDictionary(s => s, s => action + ":" + s));
            void Played(string expected, string what, string? said = null) { feedback.Poll(); Same(played, expected, what); Same(told, said ?? expected, what + ", told"); played.Clear(); told.Clear(); }
            foreach (var action in BridgeAction.All)
            {
                var binding = Binding(action.Id, [.. action.Sounds.Select(s => s.Id)]); require(action.Sounds.Count > 1, action.Id + " has no states.");
                Switch(action.Id, action.Sounds[^1].State); // by the keyboard, earlier
                foreach (var slot in action.Sounds)
                {
                    feedback.Before(binding); Played("", action.Id + ": before"); Switch(action.Id, slot.State); feedback.After(binding);
                    Played(action.Id + ":" + slot.Id, action.Id + ": " + slot.Name); Played("", action.Id + ": once");
                }
                now += SoundFeedback.Patience; feedback.Poll(); require(!feedback.Poll(), action.Id + ": still waiting"); Switch(action.Id, 0); Played("", action.Id + ": not asked for");
            }
            // The module refuses it; only one of the two has a sound; none has; a mode without a name here.
            var engine = Binding("engineToggleKey", "on"); feedback.Before(engine); feedback.After(engine); Played("", "Refused by the module."); Switch("engineToggleKey", 0); Played("", "No sound for off.", "engineToggleKey:off");
            var silent = Binding("audioToggleKey"); feedback.Before(silent); Switch("audioToggleKey", 1); Played("", "No sounds.", "audioToggleKey:on"); feedback.After(silent);
            var frames = Binding("frameGenModeKey", "auto"); feedback.Before(frames); Switch("frameGenModeKey", 3); Played("", "No sound for 3x.", "frameGenModeKey:3x"); Switch("frameGenModeKey", 4); Played("", "A mode without a name."); feedback.After(frames);
            // Pressed again before the first change is there; the count of switches wraps; DCS gone.
            var dlss = Binding("neuralToggleKey", "on", "off"); module["neuralToggleKey"] = new(0xFFFF, 0); feedback.Before(dlss); feedback.After(dlss); feedback.Before(dlss); feedback.After(dlss);
            Switch("neuralToggleKey", 1); feedback.Poll(); Switch("neuralToggleKey", 0); Played("neuralToggleKey:on neuralToggleKey:off", "Two presses.");
            there = false; Played("", "No DCS."); now += SoundFeedback.Patience; feedback.Poll(); feedback.Before(dlss); require(!feedback.Poll(), "Waits for a DCS that is not there.");
        });

        test("Bindings: the window records everything held together, or only the last of it, or just shows it, and gives up by itself", () =>
        {
            var now = 0L; using var recorder = new BindingRecorder([new(Stick, "Stick", 32, 1)], () => now);
            require(recorder.Poll() is { State: "idle", Devices.Count: 0 }, "Before opening."); recorder.Open(); require(recorder.Poll().Devices.Count == 1, "Devices.");
            recorder.Feed(new(Button(Stick, 0), true)); require(recorder.Poll().Inputs.Count == 0, "Recorded without being asked.");
            recorder.Record(RecordMode.Together); recorder.Feed(new(Button(Stick, 0), true)); recorder.Feed(new(Key(0x4B), true));
            require(recorder.Poll() is { State: "recording", Inputs.Count: 2 }, "Two held."); recorder.Feed(new(Key(0x4B), false)); require(recorder.Poll() is { State: "done", Inputs.Count: 2 }, "Let go.");
            // A stick with a modifier of its own: its button 2, then what it makes of the next one, button 64.
            recorder.Record(RecordMode.Last); recorder.Feed(new(Button(Stick, 4), false)); recorder.Feed(new(Button(Stick, 1), true)); recorder.Feed(new(Button(Stick, 63), true));
            require(recorder.Poll() is { State: "recording", Inputs.Count: 2 }, "Shows both."); recorder.Feed(new(Button(Stick, 1), false));
            require(recorder.Poll() is { State: "done", Inputs: [{ Button: 63 }] }, "Only the last.");
            foreach (var first in new[] { 0, 1, 2, 3, 4 }) recorder.Feed(new(Button(Stick, first), false));
            recorder.Record(RecordMode.Last); foreach (var first in new[] { 0, 1, 2, 3, 4 }) recorder.Feed(new(Button(Stick, first), true));
            recorder.Feed(new(Button(Stick, 0), false)); require(recorder.Poll() is { State: "done", Inputs: [{ Button: 4 }] }, "The last of more than a combination takes.");
            // Shown: held or last held, in order, for as long as it is on; nothing is ever done.
            recorder.Record(RecordMode.Show); require(recorder.Poll() is { State: "showing", Inputs.Count: 0 }, "Nothing yet.");
            recorder.Feed(new(Button(Stick, 1), true)); recorder.Feed(new(Button(Stick, 63), true)); recorder.Feed(new(Button(Stick, 63), false)); recorder.Feed(new(Button(Stick, 1), false));
            now += 60000; require(recorder.Poll() is { State: "showing", Inputs: [{ Button: 1 }, { Button: 63 }] }, "A tap stays to be read.");
            recorder.Feed(new(Key(0x4B), true)); require(recorder.Poll() is { State: "showing", Inputs: [{ Key: 0x4B }] }, "The next press takes its place."); recorder.Feed(new(Key(0x4B), false));
            recorder.Feed(new(Key(0x1B), true)); require(recorder.Poll() is { State: "cancelled", Inputs.Count: 0 }, "Esc ends it."); recorder.Feed(new(Key(0x1B), false));
            recorder.Record(RecordMode.Last); recorder.Feed(new(Key(0x1B), true)); require(recorder.Poll().State == "cancelled", "Esc.");
            recorder.Record(RecordMode.Together); now += 14999; require(recorder.Poll().State == "recording", "Too soon."); now++; require(recorder.Poll().State == "timeout", "Nothing pressed.");
            recorder.Stop(); require(recorder.Poll() is { State: "idle", Inputs.Count: 0 }, "Stopped.");
        });

        test("Bindings: the page is told which of its keys are held, a tap once, and nothing else", () =>
        {
            using var recorder = new BindingRecorder([new(Stick, "Stick", 32, 1), new(Throttle, "Throttle", 32, 1)]);
            var b3 = Button(Stick, 2); var b5 = Button(Throttle, 4, "Throttle");
            void Press(params BindingInput[] inputs) { foreach (var i in inputs) recorder.Feed(new(i, true)); }
            void Release(params BindingInput[] inputs) { foreach (var i in inputs) recorder.Feed(new(i, false)); }
            void Pressed(string expected, string what) => Same(recorder.Pressed().Order(StringComparer.Ordinal), expected, what);
            recorder.Pressed(); // lists the devices
            recorder.Watch([new("engineToggleKey", [b5, b3]), new("diagnosticOverlayKey", [b3])], [new("neuralToggleKey", [Key(BindingKeys.Control), Key(BindingKeys.Shift), Key(0x7B)])]);
            Press(b5); Pressed("", "Half of it."); Press(b3); Pressed("engineToggleKey", "Both: the longer one."); Pressed("engineToggleKey", "Still held.");
            Release(b5); Pressed("", "Let go."); Release(b3); Press(b3); Release(b3); Pressed("diagnosticOverlayKey", "A tap between two looks."); Pressed("", "Once.");
            Press(Key(0x7B)); Pressed("", "Without its modifiers."); Release(Key(0x7B)); Press(Key(BindingKeys.Control), Key(BindingKeys.Shift), Key(0x7B)); Pressed("neuralToggleKey", "An ordinary key.");
            Release(Key(0x7B), Key(BindingKeys.Shift), Key(BindingKeys.Control)); Press(Key(0x4B)); Pressed("", "A key that is not on the page.");
            require(recorder.Poll().Inputs.Count == 0, "Nothing is recorded.");
            Press(b3); recorder.Watch([], []); Pressed("", "Another page."); Release(b3);
            // As in flight: which of the keys on one button it is shows once it is known.
            var now = 0L; using var timed = new BindingRecorder([new(Stick, "Stick", 32, 1)], () => now); timed.Pressed(); timed.Watch([new("engineToggleKey", [b3]), new("neuralToggleKey", [b3]) { Press = KeyPress.Long }], [], new(600, 300));
            string At(long time) { now = time; return string.Join(" ", timed.Pressed()); }
            timed.Feed(new(b3, true)); require(At(200) == "" && At(400) == "" && At(590) == "" && At(610) == "neuralToggleKey" && At(800) == "neuralToggleKey", "The long press."); timed.Feed(new(b3, false)); require(At(850) == "", "Let go.");
            timed.Feed(new(b3, true)); require(At(900) == "", "Not known yet."); timed.Feed(new(b3, false)); require(At(910) == "engineToggleKey" && At(920) == "", "The normal one, once.");
            timed.Watch([new("engineToggleKey", [b3]) { Press = KeyPress.Hold }], []); timed.Feed(new(b3, true)); require(At(930) == "" && At(1130) == "engineToggleKey" && At(3000) == "engineToggleKey", "On while held."); timed.Feed(new(b3, false)); require(At(3010) == "", "Dark once let go.");
            timed.Watch([new("engineToggleKey", [b3]) { Press = KeyPress.Hold }], [], new(Hold: 0, Gap: 100)); timed.Feed(new(b3, true)); At(3100); timed.Feed(new(b3, false)); require(At(3150) == "engineToggleKey", "Lit in the pause."); timed.Feed(new(b3, true)); require(At(3160) == "engineToggleKey", "Lit in the next pulse."); timed.Feed(new(b3, false)); At(3170); require(At(3300) == "", "Dark after the last.");
            var refused = false; try { recorder.Watch([new("engineToggleKey", [])], []); } catch (InvalidOperationException) { refused = true; } require(refused, "An empty combination.");
        });
    }
}
