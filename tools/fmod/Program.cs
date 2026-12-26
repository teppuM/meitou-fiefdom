using Meitou.Data.Fcs;

// Fiefdom's data writer: writes out\Fiefdom\Fiefdom.mod, the mod's own game records (no code). Run after changing a record here:
//   fmod [path]   (default: ..\..\out\Fiefdom\Fiefdom.mod beside this tool's folder)
// Records keep their string ids for ever: add new ones with the next number, never renumber.
string path = args.Length > 0 ? args[0] : Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "../../../../../out/Fiefdom/Fiefdom.mod"));
const string File = "Fiefdom.mod";
// The header's description is the Steam Workshop page's (the construction set uploads it from here): workshop\workshop-description.txt.
string descriptionFile = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "../../../../../workshop/workshop-description.txt"));
string description = System.IO.File.Exists(descriptionFile) ? System.IO.File.ReadAllText(descriptionFile).Replace("\r\n", "\n").TrimEnd()
    : "Fiefdom's own game records: the townspeople's daily round.";
var mod = new FcsFile { FileType = FcsFileType.V17, Version = 1, Author = "thenamejame", Description = description };

// 1: the town wander goal (task 37, Wandering town): walks between the town's public buildings.
var wander = Record(1, FcsRecordType.AiTask, "Fiefdom: wander the town");
wander.Ints["classification"] = 2;
wander.Ints["ending"] = 0;
wander.Ints["enum"] = 37;
wander.Ints["targeting"] = 0;

// 2: the residents' package: the game's Civilian day (shopping 8-17, home, bed 21-8, shooing strangers, doors) with wandering the town by day and
// sitting about in the town's public buildings (a bar is one with chairs) in the evening.
var residents = Record(2, FcsRecordType.AiPackage, "Fiefdom residents");
residents.Bools["clears existing jobs"] = false;
residents.Ints["signal func"] = 2;
residents.Ints["unloaded func"] = 4;
residents.References["inherits from"] = [new FcsReference("3107-gamedata.base", 0, 0, 0)];
List<FcsReference> day =
[
    new(wander.StringId, 9, 18, 30),
    new("96454-rebirth.mod", 18, 22, 60),
];
residents.References["Leader AI Goals"] = [.. day];
residents.References["Squad AI Goals"] = [.. day];

// 3: the visitors' package: shopping at the town's counters, sitting about in its public buildings and wandering the town, all day, looking
// after their own group.
var visitors = Record(3, FcsRecordType.AiPackage, "Fiefdom visitors");
visitors.Bools["clears existing jobs"] = false;
visitors.Ints["signal func"] = 0;
visitors.Ints["unloaded func"] = 4;
List<FcsReference> visit =
[
    new("2825-gamedata.base", 0, 24, 0),
    new("969-gamedata.base", 0, 24, 65),
    new("96454-rebirth.mod", 0, 24, 50),
    new(wander.StringId, 0, 24, 30),
];
visitors.References["Leader AI Goals"] = [.. visit];
visitors.References["Squad AI Goals"] = [.. visit];

// 4: the patrol guards' package: the game's "Guard town no shifts 24hr" (protecting allies, first aid, fighting without leaving town, law
// enforcing) with its day goal "Static guard - building", which keeps the guards standing in their own building, swapped for the game's
// "Patrol hometown" (strolling about the squad's town). Off-shift sleep is driven by Fiefdom's shift schedule (SendGuardOffShift) rather than
// a hardcoded 20-8 bed goal so night-shift and all-day guards are never pulled into bed during their shift.
var patrol = Record(4, FcsRecordType.AiPackage, "Fiefdom patrol guards");
patrol.Bools["clears existing jobs"] = false;
patrol.Ints["signal func"] = 0;
patrol.Ints["unloaded func"] = 5;
// Leader and members get the same list, so every guard patrols on their own (Patrolling town draws each walker's own point).
patrol.References["Leader AI Goals"] =
[
    new("957-gamedata.base", 0, 100, 0),
    new("965-gamedata.base", 0, 24, 0),
    new("1360-gamedata.base", 0, 100, 0),
    new("2826-gamedata.base", 0, 100, 0),
    new("959-gamedata.base", 0, 0, 0),
    new("12607-gamedata.base", 0, 24, 0),
];
patrol.References["Squad AI Goals"] = [.. patrol.References["Leader AI Goals"]];

// 5: the merchant faction shop's trade terms: 0.85 buy mult gives the player a 15% buying discount and lowers what the merchant pays when the
// player sells to them (encouraging city trading and future caravans). No vendor lists, so Fiefdom manages trickle-in stock itself without wiping
// player-sold items on restock.
var merchantShop = Record(5, FcsRecordType.SquadTemplate, "Fiefdom merchant shop");
merchantShop.Bools["is trader"] = false;
merchantShop.Bools["buys stolen"] = false;
merchantShop.Bools["buys illegal"] = false;
merchantShop.Floats["buy mult"] = 0.85f;

// 6: the town slaves' package: empty goal lists so enslaved town workers (including former campaign raiders) never retreat home, launch raid
// dialogue assaults, or climb back into their cages during daytime work; Fiefdom's own StepSlaves drives daytime work and nighttime caging.
var townSlaves = Record(6, FcsRecordType.AiPackage, "Fiefdom town slaves");
townSlaves.Bools["clears existing jobs"] = false;
townSlaves.Ints["signal func"] = 0;
townSlaves.Ints["unloaded func"] = 4;

mod.Records.Add(wander);
mod.Records.Add(residents);
mod.Records.Add(visitors);
mod.Records.Add(patrol);
mod.Records.Add(merchantShop);
mod.Records.Add(townSlaves);
mod.NextId = 7;
FcsWriter.WriteFile(mod, path);
Console.WriteLine($"wrote {mod.Records.Count} records to {path}");

static FcsRecord Record(int n, FcsRecordType type, string name) => new() { RecordType = type, Name = name, StringId = $"{n}-{File}" };
