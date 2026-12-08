# Fiefdom

<img src="art/fiefdom-icon-beta.png" alt="Fiefdom" width="320">

A code mod for [MeitouClient](https://meitou.kenshi.wiki) that turns one of your outposts into a living town. Settlers arrive and ask to live there, residents work its machines and shop counters for wages, guards patrol and patch up the wounded, and visitors come to shop. The original Kenshi ignores it.

> **This is a beta build, and it will be broken in places.** Fiefdom is going to be built on and changed heavily: features will be added, reworked or pulled out, and numbers will move. Expect an imperfect experience, back up any save you care about, and expect a later version to change how your town works. It also runs on MeitouClient's newest nightlies, which can stop it loading until an update comes out. Bug reports are very much wanted: please post them on the [MeitouClient Discord](https://discord.gg/DVAHH2n9DR) or as an [issue here on GitHub](https://github.com/teppuM/meitou-fiefdom/issues), with what happened, your MeitouClient version and your `log.txt` (and a save if you can share one).

## What it does

### Making a town

- Hover over one of your outposts and its panel (bottom right) gets a **Fiefdom** line. Press **Make a town**, then **Town window** to run it. The window grows with your screen size and the game's Interface scale, so it stays readable on large screens.
- A building's job comes from its furniture, not a label. Every machine people work, every gun turret and every shop counter is a work post. Furniture other mods add counts the same way.
- Furniture the game keeps indoors (shop counters, beds, ovens, benches, other mods' furniture too) may also stand outdoors inside a Fiefdom town, with the MeitouClient nightly of 2026-11-24 or later.
- A house gets two buttons on its own panel:
  - **Lives here** cycles between Residents, Guards, Guests and Nobody. One resident or guard lives there per bed; a public building set to Guests works as an inn where travelling visitors rent beds for the night.
  - **Boxes inside** switches between All town stock and As marked.
- Each storage box can be marked **Keep for me** or **Town stock**. Your townspeople and guards eat from town stock, fetch their machines' goods from it and put what they make in it; a box kept for you they never touch. Your own squads use every box as before. A town with townspeople and no town stock says so in its news.

### Settlers and the steward

- While the town is open and has a free bed, a group of settlers comes every few days. They are drawn from the wandering groups of the town's region, so groups other mods add to a region can settle too.
- How often groups come depends on the town's **pull**. Shops with goods and your own people in town raise it. Residents killed or leaving hungry lower it.
- You choose which races are welcome, a town cap, and the pace, and whether to let in people the region's weather (acid rain, fire, gas) would hurt.
- When a group arrives you can **Accept** or **Refuse** them yourself, or right-click one of the town's people and choose **Make town steward** to let them decide.
- The steward is a job for a townsperson (not a guard, and not one of your own squad members), paid two shifts' wages a day like a jailor; unpaid, they stop, and after three unpaid days they leave. By day they walk about town to their duties, running only when the town is under attack: they go out to meet each group of settlers at the edge of town and judge it there (or from afar once it has waited an hour), sentence prisoners in the town's cages, and give idle townspeople any open post.
- A steward from an older save who is one of your squad members or holds another job is unset, with a news line, so you can appoint a townsperson.
- Every steward keeps the hard rules: free beds and the cap. Within those, their own personality colors the call:
  - Kind stewards take in the poor.
  - Cruel stewards turn them away.
  - Smart stewards want new skills.
  - Fearful stewards refuse armed groups.
  - Traitorous stewards take bribes.
  - Dumb or maniacal stewards sometimes just get it wrong.
- Residents get their own squads. They aren't led by you and don't count toward your squad limit. They live in the house, sleep in its beds and keep a purse of their own. Robotic races (anything marked as a robot in game data, including modded robot races) need a residents' building and room under the town cap, not a bed; the same applies to robotic guards in a guardhouse.
- Right-click one of your own squad members standing in town to choose **Settle in town**, turning them into a townsperson marked as a former squad member. You can take them back later from their right-click menu (**Rejoin squad**) or from the **Residents** tab.
- Right-click any townsperson (other than a former squad member, who offers **Rejoin squad**) and choose **Talk / Hire into squad** to open a personality-tailored hiring conversation and recruit them into your squad for a skill-based fee.
- Right-click any resident, guard, or merchant and choose **Manage inventory** to open their personal inventory, equipment, backpack, and limbs window (a merchant's shop stock stays separate).
- Right-click a resident to **Evict** them.
- Your own faction's living races always appear in both the **Settlers** tab (Allowed Races) and the **Policies** tab so you can set recruitment rules and town laws for them even before outsiders of those races arrive.

### Work, wages, uniforms, titles and shops

- The **Work** tab uses a split two-pane layout with a live search bar, **All / Open / Assigned** occupancy filter, **By Type / Alphabetical / By Building** sort cycle, and category pills (**Production**, **Shops**, **Defense**, **Town Roles**, **Animals**). Every station sits on a single compact line with its location, shift or duty button, and worker stepper; selecting a station opens its live inspector on the right (assigned workers, inline assignment picker, shop goods and surplus switches, trader destination and export goods, guardhouse duty and captain controls, uniform, and job title editor). The **Overview** tab shows town summary, waiting settler groups, scrollable town news, and the daily budget estimator.
- Click eligible decorative furniture inside a Fiefdom town to toggle **Work post: Yes/No**, allowing a resident to staff it (sitting on seats or standing at the post).
- **Bed controls**: click any bed in town (including Skeleton Repair Beds) to toggle **Bed: Allowed / Bed: Forbidden**, removing forbidden beds from usable bed counts and blocking townsfolk, guards, visitors, and healing while preserving any bed assignment until re-allowed. On regular beds, you can also assign a specific resident from the bed's building panel or from **Residents -> Homes** (excluding robots and animals) so unauthorized sleepers are redirected elsewhere.
- **Custom jobs**: open the **Work** tab and press **+ New custom job** (or copy from an existing job as a baseline) to create per-town configurable jobs with ordered priority duty lists mixing native Kenshi shift-click duties and Fiefdom specialist duties. Wages scale automatically from the duties chosen, guard-class custom jobs join barracks and musters, steward auto-fill is opt-in (off by default), and custom jobs support full shifts, job titles, and uniforms.
- **Per-job and slave uniforms**: select any station on the Work tab and click **Use selected** in its right-hand inspector to set a uniform for that job (or **Clear** to stop it). Non-guard workers equip missing pieces from town stock or town shops and hand them back to town stock when leaving or switching jobs. You can also set a **Slave uniform** on the **Policies** tab (clothing and armor only, never weapons) so jailors dress enslaved workers from town stock while keeping shackles locked.
- **Display-only job titles**: every station's inspector on the Work tab (plus Steward on the Settlers tab and Guard Captain on the guardhouse inspector) lets you set Prefix and Suffix titles shared across all settlements, with a live gold preview. Titles update immediately even while paused without modifying saved character names.
- Workers get the game's own job for their post while on shift, clear leftover materials into town stock via resource ditching, and step away to eat when hungry.
- A worker tends their own machine first, then any other machine of the same kind in town that needs work (any field for a farmer), so nobody stands idle while a machine waits.
- Other mods' jobs show up too: a job another mod lets you give from a building's right-click menu gets its own line on that building, and your residents work it like any other post. Other code mods can also lend squads, share guardhouses, register custom job kinds, and adjust Fiefdom's decisions through `FiefdomApi`.
- Fiefdom only ever takes away the jobs it gave, so a job another mod gives one of your townspeople stays.
- Wages are paid at each day change, per shift worked, from your money into the worker's home purse. Unpaid workers stop, and leave after three unpaid days.
- Residents without a post earn a small outside income instead.
- **Caravan traders and caravan guards**: assign **Caravan traders** on the Work tab to load the highest-value surplus goods from town stock (above town reserves, skipping worthless items such as Water, up to 36 units when wearing a backpack) and travel to a chosen or nearest friendly town. On arrival, traders seek out the open shop offering the best value for the goods they carry; if shops are closed when they arrive, they wait in a nearby open bar (or outside if the town has no bar) until a shop opens (giving up and going home after 16 hours) before selling straight into your cats (including backpack cargo). Each trader leads a **caravan** of their own (Caravan 1, Caravan 2 and so on), and a new caravan waits at home until you press **Send out** on the trader's line; after that it trades on its own until you press **Hold**, which keeps it home once its current trip ends. Assign as many **Caravan guards** as you want (no cap); each belongs to one caravan and walks only with it. On the road a caravan travels as one group, its trader in front and the guards in formation; while the trader is down, a guard leads. Click a guard's caravan button to move them to another caravan or keep them out of all of them (marked with a star as set by hand), or press **Arrange evenly** to split the guards evenly over the caravans at home; a town steward keeps them arranged for you, leaving anyone you placed by hand where you put them. Without a steward, a new guard joins the caravan at home with the fewest guards, and nobody else is moved. Caravan guards carry first-aid kits, bandage themselves and caravan mates on the road day or night, attempt rescues when a trader is kidnapped, caged, enslaved, or critically injured, and walk back to town day or night if a trader is killed. Enslaved or captured residents stay visible on the world map even when the hide-residents map option is enabled.
- **Town animals and beast handlers**: set an **Animal cap** on the Settlers tab and right-click your organic or robotic animals in town to **Settle in town** (they live in an uncounted town animal squad and can be reclaimed with **Rejoin squad** or managed on the Residents tab). Assign **Beast handlers** on the Work tab to feed hungry organic town animals from town stock, top up Animal Feeders, and coach town animals up to the configurable training cap. Assign town animals as **Caravan pack animals** (carrying up to 40 surplus goods alongside Caravan traders), **Guard animals**, **Caravan guard animals**, or other mods' animal job offers. Caravan pack animals and caravan guard animals each belong to one caravan, as caravan guards do: shared out evenly over the caravans at home (**Arrange evenly**, or the steward), or set by hand with the caravan button on their line. Each walks only with its own caravan, and a trader loads and sells only from their own caravan's pack animals.
- A resident assigned to a **shop counter** (inside a building or outdoors as a market stall) becomes its merchant and runs their own shop. They get their own squad, purse and protected shop stock (so their stock cannot be stolen or looted), restock slowly from outside matching the stall's category (food, medicine, drugs, weapons, armor, bags, robotics or general goods), and give you a 15% discount when you buy from them (while paying 15% less than city traders when you sell to them). Focused counters earn **Specialty** bonuses (1 category: faster restocking, higher stock budget, and stronger visitor draw), **Mixed** counters (2 to 3 categories) stay at baseline, and **Overstretched** counters (4 or more categories) restock slower with lower draw. Active stocked merchants also draw more visitors to town and raise town pull. When visitors buy from a merchant, 15% goes to your money and the merchant keeps the rest in their shop purse. Changing a shop's category wipes its current stock so new goods trickle in slowly. By default, merchants never touch your town stock; you can switch **Buy town surplus** on per counter if you want them to buy excess town-stock goods (above your town's meal, first aid kit, uniform and machine reserves) at 40% wholesale to resell to visitors. Click any shop counter in the world to open its shop settings directly. Unstaffed counters stay yours at 100% takings.
- Player-customized building and workstation names (MeitouClient 0.24.4 or newer) appear automatically across the Work tab, Town tab homes list, guardhouses, resident post labels, and town news without resetting shifts or assignments.

### Jailors and town slavery

- Build prisoner cages in town and assign **Jailors** on the Work tab (one per four cages). Jailors cage downed hostiles and escaped slaves and feed hungry prisoners and slaves from town stock.
- Once a fight at a town is over (ten quiet seconds), its free guards carry every living enemy left knocked out in town or just outside it (up to the walls and gates) into the empty cages, each guard taking the nearest one, with a news line for each. Escaped slaves get the cages first, then the enemies nearest the town. When the cages run out, enemies still lying inside the town are carried out past its edge and set down there instead, so they wake outside your walls; those already outside are left where they lie until a cage frees up. Escaped slaves are never carried out. A guard whose cage is taken while he carries someone carries them out of town instead, and a guard pulled away by the captain's muster or an attack order sets his captive down. Enemies are the factions hostile to you, races the town attacks on sight, escaped slaves, and anyone seen fighting your people near the town in the last ten minutes, so raiders whose faction is not formally hostile are caged too. No jailor is needed for this.
- Every prisoner in the town's cages is listed on the **Residents** tab under **Prisoners**, with their sentence. Click the sentence to cycle **Steward decides**, **Keep caged** and **Enslave**, or click **Let go** to free them at once. The steward sentences anyone you leave to them, by their personality: honourable and kind stewards keep enemies caged and let the rest go, never enslaving anyone; most enslave enemies while slavery is allowed and let the rest go; smart and cruel stewards enslave everyone they can (cruel ones never let anyone go); fearful ones keep everyone locked up; traitorous ones let prisoners go for a bribe from their people; dumb or maniacal ones sometimes get it wrong. With no steward, prisoners you have not sentenced stay caged.
- Switch **Allow slavery** on in the **Policies** tab to have jailors enslave the prisoners sentenced to it: they strip worn gear into town stock, shave heads, equip locked shackles, dress prisoners in any configured slave uniform, let them out by day to work open town machines for free; slaves walk back into their cages at night, when hungry, when no machine is free, or when slavery is switched off. Changing the policy has the steward sentence their prisoners again.
- Enslaved workers stay out of your faction and are not attacked by your guards while obedient. If no conscious jailor is on duty while slaves are outside their cages, they will try to escape after a short time unwatched. Free any slave from the **Residents** tab or by right-clicking them (**Free slave**).

### Guards

- **Patrol guards** (unlimited, town-wide) and **Gate guards** (up to 4 per finished wall gate, flanking inside the gate facing out) are assigned directly on the **Work** tab without requiring a guardhouse. Both support shifts (Day and night, Day only, Night only, or Two shifts; off-shift guards rest in free beds in their home building).
- Setting a house's **Lives here** to **Guards** makes it a preferred guard barracks and armory: guards move into free barracks beds first (and relocate there daily when a bed opens), falling back to a free Residents bed when no barracks bed is open. Turrets remain dedicated Work posts.
- Right-click any of your characters or guards standing in town and choose **Make guard captain** to appoint a guard captain. When an enemy faction comes near the town, or anyone starts a fight inside it, a live, awake captain sounds the alarm and musters all town guards (waking sleeping and off-shift guards) to the threatened gate, or to a rally point facing the threat when the town has no gates. They hold there until the town has been clear for half a minute.
- **Guard uniform**: right-click one of your characters in town wearing the outfit you want and choose **Set as guard uniform** (their armor and their weapon; **Clear guard uniform** ends it). Any storage box inside a guardhouse is its armory and holds the uniform: a guard near the guardhouse missing a piece takes it from the armory, or buys it at a town shop that stocks it with the guards' purse. Their own clothes go into their pack (or town stock when the pack is full), never into the armory, so guards never trade clothes among themselves. Porters bring uniform pieces from town stock to the armory when guards lack them, so crafting armor into town stock keeps the guards supplied; if nobody has a piece, the town news says which. A guard who leaves hands the uniform back in. Without a uniform, guards wear their own clothes.
- Guards fight anyone hostile without leaving town.
- Guards carrying a first aid kit bandage anyone of yours in town who needs it, themselves included, and get out of bed to do it; after your own people are tended, they also bandage wounded prisoners held in town cages and enslaved town workers so captives do not bleed out. A guard without a kit fetches one from town stock, buys one from an active town merchant shop if town stock is empty, and posts a town news warning if neither has kits.
- Free awake guards and jailors clear dead bodies out of town cages and off the ground inside town, incinerating them in a town Corpse Furnace when one exists or carrying them outside the town perimeter when none exists.
- Guards walking their patrol count as free for caging, clearing bodies, bandaging, fetching kits and going to bed when hurt. A knocked-out enemy or dead body nobody can reach (on a ledge no path leads to, for example) is left alone after two failed tries, and a cage nobody can get to is left unused the same way; both are tried again after an hour of play, or as soon as the body is moved.
- Guards earn a daily wage, and leave after three unpaid days.
- **Road patrols**: assign **Patrol leaders** on the Work tab (one, plus one for every ten residents) and as many **Road guards** as you like. Each leader leads a **Road patrol** of their own (Road patrol 1, Road patrol 2 and so on); click the leader's road button to pick the town it walks to. On its shift (set on the Patrol leaders line) the patrol walks the road there and back as one group, its leader in front and its guards in formation, and fights what it meets. A short road is walked back and forth all shift; a long one once a shift, the patrol resting in a bar at the far end until its next shift. Road guards are shared out the way caravan guards are: click a guard's patrol button to move them (a star marks a guard set by hand), press **Arrange evenly**, or let the steward keep them arranged. When the leader goes down a guard takes over and another carries the leader home, and a patrol with half its people down, or whose far town turns hostile, turns home. When the town is raided, its patrols out on the road run home to help defend it; switch **Come home to defend the town in a raid** off on the Patrol leaders line to keep them on their road. Patrol leaders and Road guards earn a daily wage and leave after three unpaid days.
- Guards keep to their duty whatever your AI tab says: they don't sit on residents' chairs, go to bed in residents' beds when hurt, or haul what they carry into the town's storage (with the MeitouClient nightly of 2026-11-24 or later).

### Town life

- Residents wander the town by day and sit about in its public buildings in the evening, so a public building with chairs becomes the town's bar.
- Residents and guards sleep when tired or wounded, which is the game's own rule for your faction.
- **Porters** carry meals from town stock to any resident or guard who is getting hungry and has no food on them (the most filling food first), bring meals to hungry caged prisoners when no jailor is assigned, and when nobody needs a meal, sweep loose items off the ground inside town (skipping severed limbs and foul or rotten food) into matching town-stock storage.
- Residents greet your characters as they pass, and grumble when their wages are late or they're hungry.
- The **Overview** tab keeps the town's news: who came, who was turned away, who died, who took a post.

### Visitors and policies

- While the town is open to the public, visitor arrival cadence and concurrent group count (1 to 4 groups) scale with your town's weighted shop draw and open inns (shown on the Town tab). Visitors carry draw-scaled purses, browse 1 to 3 distinct stocked shops per visit, and move on after a few hours. A group still in town at nightfall (18:00) rents beds for the night if the town has a public building marked **Lives here: Guests** with free beds, and leaves cleanly at 8 in the morning.
- **Trader caravans**: while the town is open to the public and has a staffed shop, a trader caravan from the region or a nearby town comes to trade every couple of days (a setting). Your merchants sell it their spare goods, giving you your usual cut, and buy a few new goods for their counters from it, never paying more than your shoppers would. A friendly caravan that passes through on its own trades too, once a day at most. A caravan may not turn up at all, or may meet trouble on the road.
- The **Policies** tab lists every race and every faction seen in or near the town in the last week (switch between them with **Races** and **Factions**; factions added by other mods show up too). Set any of them to **Attack on sight** and your guards will go after them, whatever their race when you mark a faction (never prisoners in your cages, anyone being carried, or your own slaves). The game's usual relation costs apply.

### Town crime and other mods

- Fiefdom gives nobody traits and has no crime of its own. Other code mods can change how townspeople behave (wages, shifts, patience, raids, the steward's judgment, trade), add to or rework the Fiefdom window, and switch on town crime.
- Fiefdom's residents want nothing but meals and their wages. A mod can give them wants (a drink in the evening, a good bed, better clothes) and wire them in: residents spend their wages on what they want, spend free time sitting in a building such as a bar, say what they lack when they greet you, add to or take from the town's pull, and leave a town that fails them.
- With a mod that switches crime on, residents may commit crimes: pilfering town stock, skimming shop and caravan takings, taking bribes, letting prisoners out. Some are seen by your squad, a guard or a neighbour; others show only as goods going missing until the steward audits the books. Set what happens to a caught resident under **Town law** on the **Policies** tab (Notify, Fine, Exile, Cage, or let the Steward decide), and judge open cases on **Residents**, **Law**.
- Without such a mod, none of this happens and the Town law setting stays hidden.

### Settings

On the Settings screen's Mods page:

| Setting | Default | Range |
|---|---|---|
| Residents' outside income, cats a day | 35 | 0 to 200 |
| Wage per shift worked, cats | 30 | 0 to 200 |
| Guard's wage, cats a day | 100 | 0 to 400 |
| Road patrol wage, cats a day | 100 | 0 to 400 |
| Hours between visitor groups (0 for no visitors) | 24 | 0 to 96 |
| Hours between caravan visits (0: Fiefdom brings none) | 48 | 0 to 240 |
| Days starving before a resident leaves | 1 | 0.25 to 5 |
| Food kept back for meals, per resident | 2 | 0 to 20 |
| Your cut of merchant sales, percent | 15 | 0 to 50 |
| Merchant wholesale rate for town surplus, percent | 40 | 10 to 80 |
| Hours between outside stock deliveries | 4 | 1 to 24 |
| Inn bed price per night, cats | 100 | 0 to 500 |
| Hours between settler groups at full pull | 72 | 12 to 240 |
| Hiring fee for townspeople (base cats) | 3000 | 0 to 25000 |
| Beast handler training cap (0 to turn off) | 25 | 0 to 50 |
| Settler combat stat cap (0 to turn off) | 20 | 0 to 100 |
| Hide town residents on the world map (0.24.4+) | Off | On / Off |

## Getting started

1. Build a house with beds at one of your outposts, and a storage box.
2. Press **Make a town** on the outpost's Fiefdom line.
3. Set the house's **Lives here** to Residents.
4. Mark the box **Town stock** and put some food in it.
5. Open the town to settlers on the **Settlers** tab, and wait for your first group.

## Install

1. Download the zip from the [Releases](https://github.com/teppuM/meitou-fiefdom/releases) page and unzip it into Kenshi's `mods` folder, so that you have `Kenshi\mods\Fiefdom\Fiefdom.dll`, `Fiefdom.mod` and `meitou.json`.
2. Turn it on in the MeitouClient launcher's mod list.

Or subscribe on the [Steam Workshop](https://steamcommunity.com/sharedfiles/filedetails/?id=3843652260) and turn it on the same way.

It needs MeitouClient 0.24.0 or newer (verified up through 0.26.2; custom building names, town slave inventory access, and world map hiding activate automatically on 0.24.4 or newer). Older builds lack what the mod is built on and refuse to load it.

## Known limits

- Guards only bandage people while they have first aid kits. A town without guards or kits leaves wounds untreated, and untreated wounds get worse whenever their owner is out of bed.
- Each guardhouse's squad counts against the game's limit of 10 squads you lead.
- Visitors buy through the mod rather than through the game's shopping, so they don't sit in your bar.
- Guards attack an outsider on sight until they fall, but don't finish off a downed one.

## Feedback and suggestions

- **Bugs and feedback:** please report them on the [MeitouClient Discord](https://discord.gg/DVAHH2n9DR) in the [Fiefdom thread](https://discord.com/channels/1560771083626487908/1573758617037832253/1573758617037832253) or as a [GitHub issue](https://github.com/teppuM/meitou-fiefdom/issues).
- **Suggestions** are welcome, but not guaranteed to be accepted. Everyone has the right to make their own version with blackjack and hookers if they want instead.
- **DMs are welcome.** Don't be afraid to [message me on Discord](https://discord.com/users/134194201385500672) at any time about it.

## Building

- `src/Fiefdom.csproj` builds the code with the .NET 11 SDK against an official MeitouClient release folder: `dotnet build -c Release -p:MeitouBin=<release folder>/`. A self-built MeitouClient won't do: its files carry a different version number, and a mod built against them won't load in the official releases.
- `tools/fmod` writes `Fiefdom.mod`, the mod's own game records (the townspeople's packages and their town-wander goal), with the engine's own mod file writer. Run it after changing a record. Never renumber a record's id.
- `tools/fdata` reads the merged game data (AI packages, squad templates, regions) from the command line, for working out what the game's records hold.
- The mod adds a few testing rows to the F10 debug menu's Mods category:
  - bring settlers or visitors now
  - plan beds or a shop counter
  - stock the town with food or first aid kits
  - log what every townsperson is doing

## License

Public domain, under the [Unlicense](LICENSE). Fork it, change it, ship it, sell it: do whatever you want with it, no credit needed. MeitouClient itself is GPL 3.0 or later; this covers Fiefdom's own code and data.
