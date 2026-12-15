using Mono.Cecil;
using Mono.Cecil.Cil;
using RuntimeNPCEditor;

int checks = 0;
void Check(bool condition, string message)
{
    if (!condition) throw new Exception(message);
    checks++;
}

Check(EditorDataRules.TotalCaps.SequenceEqual(new[] { 14, 49, 79, 100 }),
    "Dropdown must contain exactly the native total-cap stages.");
foreach (int level in Enumerable.Range(0, 101))
{
    foreach (int cap in EditorDataRules.TotalCaps)
        Check(EditorDataRules.ValidatePlayerValues(level, level + 10, cap, out _),
            "Valid native values rejected.");
}
foreach (int cap in Enumerable.Range(0, 111).Except(EditorDataRules.TotalCaps))
    Check(!EditorDataRules.ValidatePlayerValues(0, 10, cap, out _),
        "Unsupported total cap accepted.");
foreach (var invalid in new[] { (-1, 10, 14), (101, 10, 14), (10, -1, 14), (10, 111, 14) })
    Check(!EditorDataRules.ValidatePlayerValues(invalid.Item1, invalid.Item2,
        invalid.Item3, out _), "Out-of-range player edit accepted.");

Check(!EditorDataRules.IsSavedSelection(3, 3), "New unsaved entry is not a saved selection.");
Check(!EditorDataRules.IsSavedSelection(-1, 3), "Negative index accepted.");
Check(!EditorDataRules.IsSavedSelection(0, 0), "Empty list index accepted.");
Check(EditorDataRules.IsSavedSelection(2, 3), "Last valid selection rejected.");
Check(EditorDataRules.KnowledgeTextChanged("Old", "Lore", "New", "Lore"),
    "Renaming must regenerate the word cloud.");
Check(!EditorDataRules.KnowledgeTextChanged("Name", "Lore", "Name", "Lore"),
    "Visibility-only change must preserve the word cloud.");
Check(EditorDataRules.KnowledgeNamesMatch("%PLAYER_NAME%'s spouse", "Miyo's spouse",
    "Miyo", "Tini"), "Player-name expansion duplicated an entry.");
Check(EditorDataRules.KnowledgeNamesMatch("%NAME%'s friend", "tini's friend",
    "Miyo", "Tini"), "NPC-name expansion duplicated an entry.");
Check(!EditorDataRules.KnowledgeNamesMatch("Miyo's spouse", "Other's spouse",
    "Miyo", "Tini"), "Distinct knowledge entries merged.");

foreach (string? invalid in new string?[] { null, "", " ", "None", "custom:", "custom:  " })
    Check(!EditorDataRules.IsUsableOwner(invalid), "Unregistered NPC accepted.");
Check(EditorDataRules.CustomNpcKey("Seraphine") == "custom:Seraphine"
    && EditorDataRules.CustomNpcKey("  ") == "", "Custom identity not stable.");

var rows = new List<(string Key, string Source, bool Active)>();
var preview = new RoutinePreview<string>(key => key, (key, source, active) => rows.Add((key, source, active)));
preview.Add("sleep", "ACTIVE", true);
preview.Add("sleep", "DEFINED");
preview.Add("work", "DEFINED");
int rng = 17;
var hours = new List<int>();
string? Select(int hour)
{
    hours.Add(hour);
    rng++;
    return hour switch { 6 or 7 => "bake", 8 => "work", 22 => "sleep", _ => null };
}
preview.AddSchedule(true, Select, () => rng, state => rng = state);
Check(hours.Count == 0 && rng == 17, "Custom preview called the Lua selector.");
preview.AddSchedule(false, Select, () => rng, state => rng = state);
Check(hours.SequenceEqual(Enumerable.Range(0, 24)), "Base-game schedule lookup missed an hour.");
Check(rng == 17, "Preview advanced gameplay RNG.");
preview.AddSaved(new Dictionary<string, int> { ["work"] = 1, ["storm"] = 2 },
    (key, value) => value == 2 ? key : throw new Exception("Rebuilt a duplicate saved action."));
Check(rows.SequenceEqual(new[] { ("sleep", "ACTIVE", true), ("work", "DEFINED", false),
    ("bake", "06:00", false), ("storm", "SAVED", false) }), "Incorrect routine ordering or deduplication.");
try
{
    preview.AddSchedule(false, _ => { rng++; throw new InvalidOperationException(); },
        () => rng, state => rng = state);
}
catch (InvalidOperationException) { }
Check(rng == 17, "Failed preview did not restore RNG.");

var overlay = new KnowledgeOverlay<object>();
object original = new(), untouched = new(), installed = new(), added = new(), external = new(), revision = new();
var live = new List<object> { original, untouched };
overlay.Install(live, 0, installed);
overlay.Install(live, -1, added);
overlay.Finish(live, revision, "Player");
Check(overlay.IsCurrent(live, revision, "Player"), "Unchanged knowledge needs no rebuild.");
Check(!overlay.IsCurrent(live, revision, "Renamed") && !overlay.IsCurrent(live, new object(), "Player"),
    "A rename or revised knowledge did not invalidate the overlay.");
Check(overlay.Originals(live).SequenceEqual(new[] { original, untouched })
    && live.SequenceEqual(new[] { installed, untouched, added }), "Original view modified live knowledge.");
live.Insert(0, external);
overlay.Clear(live);
Check(live.SequenceEqual(new[] { external, original, untouched }), "Lost unrelated changes during cleanup.");
overlay.Install(live, 1, installed);
overlay.Finish(live, revision, "Player");
live[1] = added;
Check(!overlay.IsCurrent(live, revision, "Player"), "Same-size replacement was not detected.");
overlay.Clear(live);
Check(ReferenceEquals(live[1], added), "Cleanup overwrote a third party replacement.");

string fixture = Path.Combine(Path.GetTempPath(), "NPCEditor-regression-" + Guid.NewGuid().ToString("N"));
Directory.CreateDirectory(fixture);
try
{
    string file = Path.Combine(fixture, "save.json");
    AtomicFile.WriteAllText(file, "first");
    AtomicFile.WriteAllText(file, "second");
    Check(File.ReadAllText(file) == "second", "Atomic replacement failed.");
    Check(File.ReadAllText(file + ".bak") == "first", "Previous save not backed up.");
    AtomicFile.WriteAllText(file, "third");
    Check(File.ReadAllText(file + ".bak") == "second", "Backup did not advance.");
    using (var locked = File.Open(file, FileMode.Open, FileAccess.Read, FileShare.None))
    {
        bool failed = false;
        try { AtomicFile.WriteAllText(file, "must not replace"); }
        catch (IOException) { failed = true; }
        Check(failed, "Expected locked destination write to fail on Windows.");
    }
    Check(File.ReadAllText(file) == "third", "Failed write damaged previous save.");
    Check(!Directory.GetFiles(fixture, "*.tmp-*").Any(), "Temporary file leaked.");
}
finally { Directory.Delete(fixture, recursive: true); }

// Inspect the real compiled plugin without requiring Unity's native runtime.
// This guards the original regression across ALL hooks and compiler-generated
// async/lambda bodies, rather than only testing a duplicate of the logic.
if (args.Length != 1) throw new ArgumentException("Pass the built RuntimeNPCEditor.dll path.");
using var assembly = AssemblyDefinition.ReadAssembly(args[0]);
IEnumerable<TypeDefinition> Flatten(TypeDefinition type) =>
    new[] { type }.Concat(type.NestedTypes.SelectMany(Flatten));
var types = assembly.MainModule.Types.SelectMany(Flatten).ToArray();
var methods = types.SelectMany(type => type.Methods).Where(method => method.HasBody).ToArray();
var writes = methods.SelectMany(method => method.Body.Instructions
    .Where(i => i.OpCode == OpCodes.Stfld && i.Operand is FieldReference field
        && field.DeclaringType.FullName == "NeuralNPC"
        && new[] { "relationshipLevel", "relationshipLevelDailyCap", "relationshipLevelTotalCap" }
            .Contains(field.Name)).Select(i => (method, field: (FieldReference)i.Operand))).ToArray();
Check(writes.Length == 3, "Expected only the three explicit one-time player-value writes.");
Check(writes.All(write => write.method.DeclaringType.Name == "NativeNPCEditorWindow"
    && write.method.Name == "SavePlayerRelationship"),
    "A code path other than explicit Apply can overwrite native relationship progress.");
Check(writes.Count(write => write.field.Name == "relationshipLevel") == 1,
    "A reset or background hook can overwrite the player's earned level.");
foreach (var method in methods)
{
    foreach (var instruction in method.Body.Instructions.Where(i => i.OpCode == OpCodes.Stfld
        && i.Operand is FieldReference f && f.Name == "playerRelationshipEnabled"))
        Check(instruction.Previous.OpCode == OpCodes.Ldc_I4_0,
            "A code path re-enables legacy numeric locks.");
}
var normalize = methods.Single(m => m.Name == "NormalizeSave");
Check(normalize.Body.Instructions.Any(i => i.OpCode == OpCodes.Stfld
    && i.Operand is FieldReference f && f.Name == "playerRelationshipEnabled"),
    "Legacy numeric locks are not disabled on load.");
var window = types.Single(t => t.Name == "NativeNPCEditorWindow");
Check(!window.Methods.Any(method => method.Name == "RestorePlayerRelationshipProgression"),
    "The retired repair action must not be present.");
Check(window.Fields.Single(f => f.Name == "playerRelationshipTotalCap").FieldType.Name == "Button",
    "Total cap regressed to a free-text input.");
bool Calls(MethodDefinition method, string target) => method.Body.Instructions.Any(
    i => i.Operand is MethodReference called && called.Name == target);
Check(!types.Any(t => t.Name.Contains("RoutineCatalog")) && !methods.Any(m =>
    m.Name.Contains("ObserveRoutine") || m.Name.Contains("Catalog")
    || m.Body.Instructions.Any(i => i.Operand is string s && s.Contains("routine-catalog"))),
    "The compiled plugin still contains a permanent routine catalog.");
Check(methods.Count(m => Calls(m, "GetNPCRoutine")) == 1
    && methods.Single(m => Calls(m, "GetNPCRoutine")).Name.Contains("ResolveRoutines"),
    "Hourly lookups should run only in the live routine browser.");
Check(!Calls(methods.Single(m => m.Name == "SynchronizeLiveKnowledge"), "ApplyNpcOverride"),
    "Conversation synchronization replays other overrides.");
Check(!Calls(window.Methods.Single(m => m.Name == "SavePlayerRelationship"), "CommitNpcData"),
    "One-time player values must not create an override.");
Check(Calls(methods.Single(m => m.Name == "ApplyNormalRoutine"), "IsCurrentRoutineOverrideRoutine")
    && Calls(methods.Single(m => m.Name == "RestoreLoadedRoutine"), "IsCurrentRoutineOverrideRoutine"),
    "A scripted routine could be overwritten.");
Console.WriteLine($"PASS: {checks} checks (live routines, knowledge, save files, relationships, compiled hooks).");
