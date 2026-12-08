using Meitou.Modding;

namespace Fiefdom;

/// <summary>
/// Fiefdom's settings on the Settings screen's Mods page. The numbers are starting values to tune in play; the simulation reads them in its own
/// serial steps.
/// </summary>
public sealed class FiefdomSettings
{
    /// <summary>
    /// The settings the mod runs on (set when the mod starts; the defaults until then).
    /// </summary>
    public static FiefdomSettings Current { get; set; } = new();

    /// <summary>
    /// What each resident earns a game day from odd jobs outside the town, into their home's purse.
    /// </summary>
    [Setting("Residents' outside income (cats a day)", Hint = "What each resident earns a day from odd jobs outside the town. Keep it below a day's food, or nobody takes a job.", Min = 0, Max = 200, Step = 5)]
    public int OutsideIncome { get; set; } = 35;

    /// <summary>
    /// What a worker earns for each shift worked (day 7:00 to 19:00, night the rest), from the player's money at each day change.
    /// </summary>
    [Setting("Wage per shift worked (cats)", Hint = "Paid from your money at each day change, for each day or night shift a worker spent on their post (merchants take no wage). Unpaid workers stop; three days unpaid and they leave.", Min = 0, Max = 200, Step = 5)]
    public int WagePerShift { get; set; } = 30;

    /// <summary>
    /// What a guard earns a game day, from the player's money at each day change.
    /// </summary>
    [Setting("Guard's wage (cats a day)", Hint = "Paid from your money at each day change to every guard. Three days unpaid and a guard leaves.", Min = 0, Max = 400, Step = 10)]
    public int GuardWagePerDay { get; set; } = 100;

    /// <summary>
    /// What a Patrol leader or Road guard earns a game day, from the player's money at each day change.
    /// </summary>
    [Setting("Road patrol wage (cats a day)", Hint = "Paid from your money at each day change to every Patrol leader and Road guard. Three days unpaid and they leave.", Min = 0, Max = 400, Step = 10)]
    public int PatrolWagePerDay { get; set; } = 100;

    /// <summary>
    /// Base game hours between settler groups at a full pull of 100 (default 72, three game days), before pace and a random spread.
    /// </summary>
    [Setting("Settlers: base hours between groups", Hint = "Base game hours between settler groups at full pull (100), before Slow/Normal/Fast pace and a random spread (plus or minus 25%). Default 72 (3 game days).", Min = 12, Max = 240, Step = 6)]
    public int SettlerHours { get; set; } = 72;

    /// <summary>
    /// How often visitors come to a town open to the public.
    /// </summary>
    [Setting("Visitors: hours between groups", Hint = "While a town is open to the public, a group from the region comes to shop and sit about for a few hours about this often. 0: no visitors.", Min = 0, Max = 96, Step = 6)]
    public int VisitorHours { get; set; } = 24;

    /// <summary>
    /// How often a trader caravan from the region comes to trade with a town's merchants.
    /// </summary>
    [Setting("Caravans: hours between visits", Hint = "While a town is open to the public and has a staffed merchant shop, a trader caravan from the region comes about this often to buy the merchants' spare goods and sell them new ones. Caravans that pass through on their own trade too. 0: Fiefdom brings none.", Min = 0, Max = 240, Step = 12)]
    public int CaravanHours { get; set; } = 48;

    /// <summary>
    /// How long a resident goes starving before leaving the town.
    /// </summary>
    [Setting("Days starving before a resident leaves", Hint = "A resident who stays starving this long leaves the town rather than starve in the street.", Min = 0.25, Max = 5, Step = 0.25)]
    public double StarvingDaysBeforeLeaving { get; set; } = 1;

    /// <summary>
    /// How many food items per resident merchants leave in town stock for meals.
    /// </summary>
    [Setting("Food kept back for meals (per resident)", Hint = "Merchants never take the town's last food for their counters: this many food items per resident stay in town stock.", Min = 0, Max = 20, Step = 1)]
    public int FoodKeptPerResident { get; set; } = 2;

    /// <summary>
    /// What cut of a merchant's visitor sales goes to the player, in percent; the merchant keeps the rest in their shop purse.
    /// </summary>
    [Setting("Your cut of merchant sales (%)", Hint = "Of every sale a town merchant makes to a visitor, this share goes to your money and the merchant keeps the rest in their shop purse.", Min = 0, Max = 50, Step = 5)]
    public int PlayerSalesCutPercent { get; set; } = 15;

    /// <summary>
    /// What percent of base value a merchant pays you when buying surplus goods from town stock (only for shops with Buy town surplus switched on).
    /// </summary>
    [Setting("Merchant wholesale rate for town surplus (%)", Hint = "When Buy town surplus is switched on for a shop, the merchant pays you this percent of base value from their purse for excess town-stock goods.", Min = 10, Max = 80, Step = 5)]
    public int MerchantWholesalePercent { get; set; } = 40;

    /// <summary>
    /// How often, in game hours, each active merchant shop receives a small trickle of outside stock.
    /// </summary>
    [Setting("Hours between outside stock deliveries", Hint = "How often each active merchant shop trickles in a small batch of outside goods matching its category.", Min = 1, Max = 24, Step = 1)]
    public int ShopTrickleHours { get; set; } = 4;

    /// <summary>
    /// What each overnight visitor pays to sleep in a bed at a public guest building (inn), in cats.
    /// </summary>
    [Setting("Inn bed price per night (cats)", Hint = "What each visiting traveller pays you for a bed for the night in a public building marked Lives here: Guests. 0: free beds.", Min = 0, Max = 500, Step = 10)]
    public int InnNightPrice { get; set; } = 100;

    /// <summary>
    /// Base hiring fee in cats when recruiting a townsperson directly into your squad through conversation (higher-skilled townspeople cost more).
    /// </summary>
    [Setting("Hiring fee for townspeople (base cats)", Hint = "Base fee in cats to hire a townsperson directly into your squad through dialogue. Skilled townspeople ask for more above this base. 0: free.", Min = 0, Max = 25000, Step = 500)]
    public int HireBaseFee { get; set; } = 3000;

    /// <summary>
    /// Maximum skill level a Beast handler can train town animals up to (Melee Attack, Melee Defense, Toughness, Athletics, Strength). 0 turns training off.
    /// </summary>
    [Setting("Beast handler training cap (0 to turn off)", Hint = "Maximum skill level a town Beast handler can coach town animals up to (combat and physical skills). 0 disables beast training.", Min = 0, Max = 50, Step = 5)]
    public int BeastTrainingCap { get; set; } = 25;

    /// <summary>
    /// Maximum combat stat level for newly arriving wandering settlers (0 turns the cap off; does not affect your own squad members settled in town).
    /// </summary>
    [Setting("Settler combat stat cap (0 to turn off)", Hint = "Trims newly arriving wandering settlers' combat stats down to this cap (with a small random spread below it) so elite patrols do not overshadow your squad. 0 turns the cap off.", Min = 0, Max = 100, Step = 5)]
    public int SettlerCombatStatCap { get; set; } = 20;

    /// <summary>
    /// Whether to hide unselected Fiefdom town residents, guards, merchants, animals, and town slaves' blue dots on the world map (requires MeitouClient 0.24.4+).
    /// </summary>
    [Setting("Hide town residents on the world map", Hint = "Hides Fiefdom residents, guards, merchants, town animals, and town slaves on the world map (selected characters still show). Requires MeitouClient 0.24.4 or newer.")]
    public bool HideSettlersOnMap { get; set; } = false;
}
