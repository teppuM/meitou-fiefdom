namespace Fiefdom;

public sealed partial class FiefdomSystem
{
    /// <summary>
    /// Clears all non-persisted runtime caches, active walk/round trackers, failure/retry maps, and transient session state.
    /// Called from both <see cref="Read"/> (before early exit on newer save versions) and <see cref="Ready"/> so no transient
    /// <see cref="Meitou.Simulation.CharacterId"/> or cached <see cref="Meitou.Simulation.Construction.BuildSite"/> reference can ever leak
    /// across world reloads. Never clears persisted save collections.
    /// </summary>
    void ClearTransientRuntimeState()
    {
        // World / view / hook caches
        InvalidateWorldIndex();
        _repairedTownRadii.Clear();
        _detachedAnyFoliageRock = false;
        _seenRevision = -1;
        _checkedDay = -1;
        _stores = TownStores.Empty;
        _keepDitch = [];
        _bedFilter = BedFilterSnapshot.Empty;
        ResetStoreCache();
        _brokenDecisions.Clear();
        _brokenCaravanSales.Clear();
        _brokenCrime.Clear();
        _brokenCageFilters.Clear();
        _brokenTownAreas.Clear();
        _brokenBedFilters.Clear();
        _brokenResidentFilters.Clear();
        _refusedBeds.Clear();
        _refusedBedsScratch.Clear();
        _seenBedFilterVersion = -1;
        _brokenExecutions.Clear();
        _testingThieves.Clear();
        _reportedRoles.Clear();
        _lastResidentStatus.Clear();
        _hireTalkBySeat.Clear();
        _caravanLook = 0;

        // Settler & visitor travel tracking
        _platoons.Clear();
        _walking.Clear();
        _visitorShopPlans.Clear();
        _visitorShopDoneAt.Clear();
        _cityShopperPlans.Clear();
        _cityInnStays.Clear();
        _cityNextInnAt.Clear();
        _cityInnReloadPending = true;
        _seenStates.Clear();
        _lastDistance.Clear();
        _hurry.Clear();
        _hurryMinSize.Clear();
        _settlerMisses.Clear();

        // Work posts, merchants, runners, butchers, unloading, cosmetic posts
        _posts.Clear();
        _postsAt = (-1, -1);
        _lastBill.Clear();
        _refused.Clear();
        _trips.Clear();
        _restockFrom.Clear();
        _counterSpots.Clear();
        _customerCounterSpots.Clear();
        _merchantWalkRetry.Clear();
        _autoHauledSites.Clear();
        _rounds.Clear();
        ClearRunnersRuntime();
        ClearLocalLifeRuntime();
        ClearCityPropertyRuntime();
        _idleSince.Clear();
        ClearUnloadRuntime();
        _cosmeticWalking.Clear();
        _customOnShift.Clear();
        _customBedCache.Clear();
        _customFightCache.Clear();
        _clutterScratch.Clear();
        _crimeStockScratch.Clear();
        _roadSquads.Clear();
        _caged.Clear();
        _townSeatsTick = -1;
        _townSeatsByTown.Clear();
        _townStrollTick = -1;
        _townStrollByTown.Clear();
        _patrolWaypointsTick = -1;
        _patrolWaypointsByTown.Clear();
        _inTransitCaptives.Clear();
        _activeConvoyEscorts.Clear();
        _activeConvoyAnimals.Clear();
        _cappedConvoyMembers.Clear();
        _needConvoySpeedCapSync = false;

        // Animals & handlers
        _handlerRounds.Clear();
        _animalBoxSkip.Clear();
        _animalTrainedTick.Clear();
        _animalTetherWalk.Clear();
        ClearIncineratorRuntime();

        // Jailors, slaves, captives, corpses, executions
        _jailorRounds.Clear();
        _slaveUnwatchedSince.Clear();
        _captiveJobs.Clear();
        _captiveRetry.Clear();
        _noCarryOut.Clear();
        _reachFails.Clear();
        _corpseCarryFails.Clear();
        _cageFails.Clear();
        _corpseJobs.Clear();
        _corpseRetry.Clear();
        _dumpedCorpses.Clear();
        _foughtTown.Clear();
        _lastFight.Clear();
        _haulHeldLogged.Clear();
        _executions.Clear();
        _executionRetry.Clear();
        _pendingVanillaReleases.Clear();

        // Guards, musters, patrols, greetings, hunts
        _squadOptionsSent.Clear();
        _patrolStep.Clear();
        _patrolWalks.Clear();
        _stuckNavChecks.Clear();
        _gatePostActive.Clear();
        _gateRetry.Clear();
        _mustered.Clear();
        _musterActive.Clear();
        _musterRetry.Clear();
        _nearSince.Clear();
        _musterHeldLogged.Clear();
        _lastMusterNews.Clear();
        _lastMusterNone.Clear();
        _greeted.Clear();
        _lastGreeting.Clear();
        _hunts.Clear();
        _patrolSupplyWarnDay.Clear();
        _threatSeen.Clear();
        _patrolSquads.Clear();

        // Medics, kits, beds, uniforms, traders, steward
        _kitTrips.Clear();
        _kitWalking.Clear();
        _kitTripIsRobot.Clear();
        _kitTripAmmo.Clear();
        _kitFetchedHoldUntil.Clear();
        _treating.Clear();
        _treatRetry.Clear();
        _treatPairSkip.Clear();
        _bedHealing.Clear();
        _bedHealFightCache.Clear();
        _bedHealingReloadPending = true;
        _bedRedirected.Clear();
        _unfit.Clear();
        _uniformSample.Clear();
        _shortTold.Clear();
        _traderCooldown.Clear();
        _caravanReturnWalk.Clear();
        _stewardDuty.Clear();
        _sentenceOutSince.Clear();
    }
}
