using System;
using System.Collections.Generic;
using RimWorld;
using UnityEngine;
using Verse;
using Verse.AI;

namespace WardrobeAttendant
{
    public class WorkGiver_WardrobeAttendant : WorkGiver_Scanner
    {
        private const int JobResultCacheMaxAgeTicks = 300;

        private const float EarlyReplacementScoreMargin = 5f;

        private static readonly List<ApparelLayerDef> AllApparelLayers =
            new List<ApparelLayerDef>();

        private static readonly Dictionary<Map, WardrobeJobScanCache> ScanCaches =
            new Dictionary<Map, WardrobeJobScanCache>();

        private static readonly Dictionary<Map, WardrobeApparelCache> ApparelCaches =
            new Dictionary<Map, WardrobeApparelCache>();

        private static readonly HashSet<ThingDef> ProtectedExactDefsScratch =
            new HashSet<ThingDef>();

        private static readonly List<ThingDef> AvailableExactDefsScratch =
            new List<ThingDef>();

        private static readonly List<long> StaleJobResultKeysScratch =
            new List<long>();

        private static readonly Dictionary<int, int> EnvDebugLogSignature =
            new Dictionary<int, int>();

        private static readonly Dictionary<int, int> EnvDebugLogTick =
            new Dictionary<int, int>();

        private static readonly Dictionary<int, int> NoJobDebugLogTick =
            new Dictionary<int, int>();

        private const int EnvDebugLogIntervalTicks = 2500;
        private const int NoJobDebugLogIntervalTicks = 600;

        private static string YesNo(bool value)
        {
            return value ? "Y" : "N";
        }

        private static string DescribeSlotSettings(WardrobeSlot slot)
        {
            if (slot == null)
            {
                return "slot=null";
            }

            return
                $"'{slot.slotName}' mode={slot.mode}, " +
                $"auto={YesNo(slot.autoEnvironment)}, " +
                $"blockRemovalInDanger={YesNo(slot.blockRemovalInDanger)}, " +
                $"protection={YesNo(slot.useProtectionPriorities)}, " +
                $"armor={YesNo(slot.prioritizeArmor)}/" +
                $"{YesNo(slot.prioritizeArmorBlunt)}/" +
                $"{YesNo(slot.prioritizeArmorHeat)}, " +
                $"manual(cold/heat/tox/vac)=" +
                $"{YesNo(slot.prioritizeCold)}/{YesNo(slot.prioritizeHeat)}/" +
                $"{YesNo(slot.prioritizeToxicity)}/{YesNo(slot.prioritizeVacuum)}, " +
                $"threshold={(slot.useDurabilityThreshold ? slot.durabilityThreshold.ToString("0.##") : "off")}, " +
                $"earlyReplacement={YesNo(slot.allowEarlyReplacement)}, " +
                $"removeAtThreshold={YesNo(slot.removeAtDurabilityThreshold)}";
        }

        private static string DescribeScore(
            Apparel apparel,
            WardrobeSlot slot,
            WardrobeEnvironmentContext env)
        {
            if (apparel == null || slot == null)
            {
                return "n/a";
            }

            float total = GetScore(apparel, slot, env);

            if (!slot.HasProtectionPriorities)
            {
                return total.ToString("0.##") + " (default scoring)";
            }

            var parts = new List<string>
            {
                "cond=" + (GetCondition(apparel) * 10f).ToString("0.##")
            };

            if (slot.prioritizeArmor)
            {
                parts.Add("sharp=" +
                    (apparel.GetStatValue(StatDefOf.ArmorRating_Sharp) * 100f).ToString("0.##"));
            }

            if (slot.prioritizeArmorBlunt)
            {
                parts.Add("blunt=" +
                    (apparel.GetStatValue(StatDefOf.ArmorRating_Blunt) * 100f).ToString("0.##"));
            }

            if (slot.prioritizeArmorHeat)
            {
                parts.Add("armorHeat=" +
                    (apparel.GetStatValue(StatDefOf.ArmorRating_Heat) * 100f).ToString("0.##"));
            }

            if (slot.autoEnvironment && env != null)
            {
                float coldW = 10f + (env.ColdHazard ? 500f : 0f) + (env.ColdEffect ? 200f : 0f);
                float heatW = 10f + (env.HeatHazard ? 500f : 0f) + (env.HeatEffect ? 200f : 0f);
                float toxW = 10f + (env.ToxicityHazard ? 800f : 0f) + (env.ToxicityEffect ? 200f : 0f);
                float vacW = 10f + (env.VacuumHazard ? 1000f : 0f) + (env.VacuumEffect ? 500f : 0f);

                float cold = Mathf.Clamp01(
                    GetColdInsulationBenefit(apparel) / 100f) * coldW;
                float heat = Mathf.Clamp01(
                    apparel.GetStatValue(StatDefOf.Insulation_Heat) / 100f) * heatW;
                float tox = Mathf.Clamp01(
                    GetEquippedStatOffset(apparel, StatDefOf.ToxicEnvironmentResistance)) * toxW;
                float vac = Mathf.Clamp01(
                    GetEquippedStatOffset(apparel, StatDefOf.VacuumResistance)) * vacW;

                parts.Add($"cold={cold:0.##}(w{coldW:0})");
                parts.Add($"heat={heat:0.##}(w{heatW:0})");
                parts.Add($"tox={tox:0.##}(w{toxW:0})");
                parts.Add($"vac={vac:0.##}(w{vacW:0})");
            }
            else
            {
                if (slot.prioritizeCold)
                {
                    parts.Add("cold=" + (Mathf.Clamp01(
                        GetColdInsulationBenefit(apparel) / 100f) * 100f).ToString("0.##"));
                }

                if (slot.prioritizeHeat)
                {
                    parts.Add("heat=" + (Mathf.Clamp01(
                        apparel.GetStatValue(StatDefOf.Insulation_Heat) / 100f) * 100f).ToString("0.##"));
                }

                if (slot.prioritizeToxicity)
                {
                    parts.Add("tox=" + (Mathf.Clamp01(GetEquippedStatOffset(
                        apparel, StatDefOf.ToxicEnvironmentResistance)) * 400f).ToString("0.##"));
                }

                if (slot.prioritizeVacuum)
                {
                    parts.Add("vac=" + (Mathf.Clamp01(GetEquippedStatOffset(
                        apparel, StatDefOf.VacuumResistance)) * 500f).ToString("0.##"));
                }
            }

            return total.ToString("0.##") + " [" + string.Join(", ", parts) + "]";
        }

        private static void LogEnvironmentDebug(
            Pawn target,
            WardrobeEnvironmentContext env,
            List<WardrobeSlot> slots)
        {
            if (!WardrobeModSettingsExtensions.DebugLoggingEnabled ||
                target == null ||
                env == null)
            {
                return;
            }

            int id = target.thingIDNumber;

            if (EnvDebugLogSignature.TryGetValue(id, out int lastSignature) &&
                lastSignature == env.Signature &&
                EnvDebugLogTick.TryGetValue(id, out int lastTick) &&
                env.Tick - lastTick < EnvDebugLogIntervalTicks)
            {
                return;
            }

            EnvDebugLogSignature[id] = env.Signature;
            EnvDebugLogTick[id] = env.Tick;

            float coldDeficit = env.ComfortMin - env.OutdoorTemp;
            float heatDeficit = env.OutdoorTemp - env.ComfortMax;

            var modes = new List<string>();

            if (slots != null)
            {
                for (int i = 0; i < slots.Count; i++)
                {
                    WardrobeSlot slot = slots[i];

                    if (slot == null || !slot.enabled)
                    {
                        continue;
                    }

                    modes.Add($"'{slot.slotName}'={GetMaintenanceMode(slot, env)}");
                }
            }

            Log.Message(
                $"[Wardrobe][Env] {target.LabelShortCap} tick={env.Tick} " +
                $"day={GenDate.DaysPassed} hour={GenLocalDate.HourInteger(target.Map)}\n" +
                $"  temp: outdoor={env.OutdoorTemp:0.0}, comfort=[{env.ComfortMin:0.0}..{env.ComfortMax:0.0}], " +
                $"coldDeficit={coldDeficit:0.0}, heatDeficit={heatDeficit:0.0}\n" +
                $"  danger: vacuum={YesNo(env.VacuumDanger)}, toxic={YesNo(env.ToxicDanger)} " +
                $"(fallout={YesNo(env.ToxicFallout)}, rain={YesNo(env.ToxicRain)}, pollution={env.PollutionPercent:P0})\n" +
                $"  effect: cold={YesNo(env.ColdEffect)}, heat={YesNo(env.HeatEffect)}, " +
                $"tox={YesNo(env.ToxicityEffect)}, vac={YesNo(env.VacuumEffect)}, " +
                $"temperatureEffect={YesNo(env.TemperatureEffectActive)}\n" +
                $"  protection: cold={YesNo(env.ColdHazard)}, heat={YesNo(env.HeatHazard)}, " +
                $"tox={YesNo(env.ToxicityHazard)}, vac={YesNo(env.VacuumHazard)}\n" +
                $"  resistance: tox={env.ToxicResistance:0.##}, vac={env.VacuumResistance:0.##}\n" +
                $"  maintenance: {(modes.Count > 0 ? string.Join(", ", modes) : "no enabled slots")}");
        }

        private static void LogNoJobDebug(
            Pawn target,
            WardrobeEnvironmentContext env,
            List<WardrobeSlot> slots,
            int candidateSlots)
        {
            if (!WardrobeModSettingsExtensions.DebugLoggingEnabled ||
                target == null)
            {
                return;
            }

            int now = Find.TickManager?.TicksGame ?? 0;
            int id = target.thingIDNumber;

            if (NoJobDebugLogTick.TryGetValue(id, out int lastTick) &&
                now - lastTick < NoJobDebugLogIntervalTicks)
            {
                return;
            }

            NoJobDebugLogTick[id] = now;

            Log.Message(
                $"[Wardrobe] No job for {target.LabelShortCap}: " +
                $"enabledSlots={candidateSlots}, " +
                $"worn={target.apparel?.WornApparel?.Count ?? 0}, " +
                $"protectionCold={YesNo(env?.ColdHazard == true)}, " +
                $"protectionHeat={YesNo(env?.HeatHazard == true)}. " +
                "Details are in the candidate rejection messages above.");
        }

        private static readonly List<int> StaleEffectTimerKeysScratch =
            new List<int>();

        private static readonly Dictionary<(int TargetId, ThingDef Def), int> ExactSlotIndexesScratch =
            new Dictionary<(int TargetId, ThingDef Def), int>();

        private static int ExactSlotIndexesTick = -1;

        private sealed class WardrobeJobScanCache
        {
            public int Tick;
            public readonly HashSet<int> DressingTargetIds = new HashSet<int>();
            public readonly HashSet<int> RemovingApparelIds = new HashSet<int>();
        }

        private sealed class WardrobeApparelCache
        {
            public int Tick;
            public List<Thing> Apparel;
        }

        private sealed class WardrobeJobResultCache
        {
            public int Tick;
            public Job Job;
        }

        private sealed class WardrobeMapEnvironment
        {
            public int Tick;
            public float OutdoorTemp;
            public float PollutionPercent;
            public bool ToxicFallout;
            public bool ToxicRain;
            public bool VacuumMap;
            public bool PollutionDanger;
        }

        private sealed class WardrobeEnvironmentContext
        {
            public int Tick;
            public float OutdoorTemp;
            public float PollutionPercent;
            public bool ToxicFallout;
            public bool ToxicRain;
            public bool VacuumMap;

            public bool ColdHazard;
            public bool HeatHazard;
            public bool ToxicityHazard;
            public bool VacuumHazard;

            public bool ColdEffect;
            public bool HeatEffect;
            public bool ToxicityEffect;
            public bool VacuumEffect;

            public bool TemperatureEffectActive;
            public bool ToxicDanger;
            public bool VacuumDanger;

            public float ComfortMin;
            public float ComfortMax;
            public float VacuumResistance;
            public float ToxicResistance;

            public int Signature;
        }

        private enum WardrobeMaintenanceMode
        {
            None,
            Vacuum,
            Toxic,
            Comfort
        }

        private static readonly Dictionary<long, WardrobeJobResultCache> JobResultCache =
            new Dictionary<long, WardrobeJobResultCache>();

        // Exact candidate cache: one map scan per (worker, target, slot) per tick
        // instead of repeated scans from job issuing, replacement checks and
        // driver revalidation paths.
        private static readonly Dictionary<(int WorkerId, int TargetId, WardrobeSlot Slot, int EnvSignature, int WornSignature), Apparel> ExactCandidateCache =
            new Dictionary<(int WorkerId, int TargetId, WardrobeSlot Slot, int EnvSignature, int WornSignature), Apparel>();

        private static int ExactCandidateCacheTick = -1;

        private static readonly Dictionary<(int PawnId, int ApparelDefHash), bool> ExactDefWearabilityCache =
            new Dictionary<(int PawnId, int ApparelDefHash), bool>();

        private static int ExactDefWearabilityCacheTick = -1;

        private static readonly Dictionary<Map, WardrobeMapEnvironment> MapEnvironmentCache =
            new Dictionary<Map, WardrobeMapEnvironment>();

        private static readonly Dictionary<Map, int> PollutionCacheTick =
            new Dictionary<Map, int>();

        private static readonly Dictionary<Map, float> PollutionCachePercent =
            new Dictionary<Map, float>();

        private static readonly Dictionary<int, int> ColdEffectOffTick =
            new Dictionary<int, int>();

        private static readonly Dictionary<int, int> HeatEffectOffTick =
            new Dictionary<int, int>();

        private static readonly Dictionary<int, int> ToxicEffectOffTick =
            new Dictionary<int, int>();

        private static readonly Dictionary<int, int> VacuumEffectOffTick =
            new Dictionary<int, int>();

        private const int EnvironmentCacheTicks = 250;
        private const int PollutionCacheTicks = 30000;
        private const int TemperatureHazardOffDelayTicks = 60000;
        private const int ToxicityHazardOffDelayTicks = 60000;
        private const int VacuumHazardOffDelayTicks = 60000;

        private const float TemperatureHazardDeficit = 5f;
        private const float AutoComfortMargin = 5f;
        private const float PollutionOnPercent = 0.30f;
        private const float PollutionOffPercent = 0.25f;

        private static HediffDef HypothermiaDef;
        private static HediffDef HeatstrokeDef;
        private static HediffDef ToxicBuildupDef;
        private static HediffDef VacuumExposureDef;
        private static bool HediffDefsResolved;

        public override ThingRequest PotentialWorkThingRequest =>
            ThingRequest.ForGroup(ThingRequestGroup.Pawn);

        public override bool HasJobOnThing(Pawn worker, Thing thing, bool forced = false)
        {
            return GetCachedJob(worker, thing, issueJob: false) != null;
        }

        private static bool TryGetExactSlotIndex(
            Pawn target,
            List<WardrobeSlot> slots,
            ThingDef apparelDef,
            out int slotIndex)
        {
            slotIndex = -1;

            if (target == null ||
                slots == null ||
                apparelDef == null)
            {
                return false;
            }

            int currentTick = Find.TickManager?.TicksGame ?? 0;

            if (ExactSlotIndexesTick != currentTick)
            {
                ExactSlotIndexesScratch.Clear();
                ExactSlotIndexesTick = currentTick;
            }

            var cacheKey = (target.thingIDNumber, apparelDef);

            if (ExactSlotIndexesScratch.TryGetValue(cacheKey, out int cachedIndex))
            {
                slotIndex = cachedIndex;
                return slotIndex >= 0;
            }

            for (int i = 0; i < slots.Count; i++)
            {
                WardrobeSlot slot = slots[i];

                if (slot == null ||
                    !slot.enabled ||
                    slot.mode != WardrobeSlotMode.ExactItem ||
                    slot.exactApparelDef != apparelDef ||
                    !IsExactSlotWearable(target, slot))
                {
                    continue;
                }

                slotIndex = i;
                break;
            }

            ExactSlotIndexesScratch[cacheKey] = slotIndex;

            return slotIndex >= 0;
        }

        public override Job JobOnThing(Pawn worker, Thing thing, bool forced = false)
        {
            var target = thing as Pawn;
            var component = WardrobeGameComponent.Get;
            var job = GetCachedJob(worker, thing, issueJob: true, out var jobSlot);

            if (job == null || target == null || component == null)
            {
                return job;
            }

            component.TryMarkTargetJobPending(target, job);

            if (job.def == WardrobeJobDefOf.WardrobeAttendant_RemoveApparel)
            {
                if (job.targetB.Thing is Apparel primaryApparel)
                {
                    component.TryMarkRemovalPending(primaryApparel, job);
                }

                if (job.targetQueueB != null)
                {
                    for (int i = 0; i < job.targetQueueB.Count; i++)
                    {
                        if (job.targetQueueB[i].Thing is Apparel additionalApparel)
                        {
                            component.TryMarkRemovalPending(additionalApparel, job);
                        }
                    }
                }
            }
            else if (job.def == JobDefOf.ForceTargetWear &&
                job.targetB.Thing is Apparel apparelToWear)
            {
                component.TryMarkLockPending(apparelToWear, job, jobSlot);
                component.TryMarkActiveWearJob(apparelToWear, job);

                MarkApparelDisplacedByEarlyReplacement(
                    target,
                    apparelToWear,
                    jobSlot);
            }
            else if (job.def == WardrobeJobDefOf.WardrobeAttendant_SelfWearApparel &&
                job.targetB.Thing is Apparel selfWearApparel)
            {
                component.TryMarkLockPending(selfWearApparel, job, jobSlot);
                component.TryMarkActiveWearJob(selfWearApparel, job);

                MarkApparelDisplacedByEarlyReplacement(
                    target,
                    selfWearApparel,
                    jobSlot);
            }

            return job;
        }

        private static void MarkApparelDisplacedByEarlyReplacement(
    Pawn target,
    Apparel candidate,
    WardrobeSlot candidateSlot)
        {
            if (target?.apparel == null ||
                target.RaceProps?.body == null ||
                candidate == null ||
                candidate.Destroyed ||
                candidate.def?.apparel == null ||
                candidateSlot == null)
            {
                return;
            }

            WardrobeGameComponent component = WardrobeGameComponent.Get;

            if (component == null ||
                !component.TryGetSlots(target, out List<WardrobeSlot> slots))
            {
                return;
            }

            int candidateSlotIndex = slots.IndexOf(candidateSlot);

            if (candidateSlotIndex < 0)
            {
                return;
            }

            ApparelPolicy policy = target.outfits?.CurrentApparelPolicy;
            HashSet<ThingDef> protectedExactDefs = GetProtectedExactDefs(target);

            List<Apparel> wornApparel = target.apparel.WornApparel;
            int slotCount = slots.Count;

            for (int i = 0; i < slotCount; i++)
            {
                WardrobeSlot slot = slots[i];

                if (slot == null ||
                    !slot.enabled ||
                    !slot.allowEarlyReplacement)
                {
                    continue;
                }

                if (slot.mode == WardrobeSlotMode.ExactItem &&
                    candidate.def != slot.exactApparelDef)
                {
                    continue;
                }

                if (!slot.AllowsApparel(candidate) ||
                    !slot.AllowsCorpseApparel(candidate))
                {
                    continue;
                }

                if (policy != null &&
                    !policy.filter.Allows(candidate))
                {
                    continue;
                }

                int wornCount = wornApparel.Count;

                for (int j = 0; j < wornCount; j++)
                {
                    Apparel worn = wornApparel[j];

                    if (worn == null ||
                        worn == candidate ||
                        worn.Destroyed ||
                        worn.def == null)
                    {
                        continue;
                    }

                    if (ApparelUtility.CanWearTogether(
                            candidate.def,
                            worn.def,
                            target.RaceProps.body))
                    {
                        continue;
                    }

                    bool isLowerExactOwned =
                        candidateSlot.mode == WardrobeSlotMode.ExactItem &&
                        TryGetExactSlotIndex(
                            target,
                            slots,
                            worn.def,
                            out int wornOwnerIndex) &&
                        wornOwnerIndex > candidateSlotIndex;

                    if (isLowerExactOwned)
                    {
                        if (IsApparelLocked(target, worn) &&
                            !candidateSlot.allowWorkerRemoveLocked)
                        {
                            continue;
                        }

                        WardrobeDisplacedApparelTracker.MarkRecentlyDisplaced(worn);
                        continue;
                    }

                    if (IsApparelLocked(target, worn) &&
                        !slot.allowWorkerRemoveLocked)
                    {
                        continue;
                    }

                    if (slot.useDurabilityThreshold &&
                        GetCondition(worn) >= slot.durabilityThreshold)
                    {
                        WardrobeDisplacedApparelTracker.MarkRecentlyDisplaced(worn);
                    }
                }
            }
        }

        private static Job GetCachedJob(Pawn worker, Thing thing, bool issueJob)
        {
            return GetCachedJob(worker, thing, issueJob, out _);
        }

        private static Job GetCachedJob(
            Pawn worker,
            Thing thing,
            bool issueJob,
            out WardrobeSlot jobSlot)
        {
            jobSlot = null;

            if (worker == null || thing == null)
            {
                return null;
            }

            long cacheKey =
                ((long)worker.thingIDNumber << 32) | (uint)thing.thingIDNumber;
            int currentTick = Find.TickManager?.TicksGame ?? 0;

            if (!issueJob &&
                JobResultCache.TryGetValue(cacheKey, out var cached) &&
                cached != null &&
                cached.Tick == currentTick)
            {
                return cached.Job;
            }

            Job job = FindJobFor(worker, thing, issueJob, out jobSlot);

            if (job == null)
            {
                JobResultCache.Remove(cacheKey);
                return null;
            }

            if (!issueJob)
            {
                if (!JobResultCache.TryGetValue(cacheKey, out var cache) ||
                    cache == null)
                {
                    cache = new WardrobeJobResultCache();
                    JobResultCache[cacheKey] = cache;
                }

                cache.Tick = currentTick;
                cache.Job = job;
            }
            else
            {
                JobResultCache.Remove(cacheKey);
            }

            return job;
        }

        // Called from WardrobeGameComponent's periodic cleanup.
        // Entries older than JobResultCacheMaxAgeTicks belong to pawns that are
        // no longer scanned and would otherwise accumulate for the whole session.

        public static void CleanupStaleJobResults(int now)
        {
            WardrobeDisplacedApparelTracker.CleanupExpiredDisplacedApparel();

            CleanupExpiredEffectTimers(
                ColdEffectOffTick,
                now,
                TemperatureHazardOffDelayTicks * 2);

            CleanupExpiredEffectTimers(
                HeatEffectOffTick,
                now,
                TemperatureHazardOffDelayTicks * 2);

            CleanupExpiredEffectTimers(
                ToxicEffectOffTick,
                now,
                ToxicityHazardOffDelayTicks * 2);

            CleanupExpiredEffectTimers(
                VacuumEffectOffTick,
                now,
                VacuumHazardOffDelayTicks * 2);

            if (JobResultCache.Count == 0)
            {
                return;
            }

            StaleJobResultKeysScratch.Clear();

            foreach (var pair in JobResultCache)
            {
                if (pair.Value == null ||
                    now - pair.Value.Tick > JobResultCacheMaxAgeTicks)
                {
                    StaleJobResultKeysScratch.Add(pair.Key);
                }
            }

            for (int i = 0; i < StaleJobResultKeysScratch.Count; i++)
            {
                JobResultCache.Remove(StaleJobResultKeysScratch[i]);
            }
        }

        private static void CleanupExpiredEffectTimers(
            Dictionary<int, int> timers,
            int now,
            int maxAgeTicks)
        {
            if (timers == null || timers.Count == 0)
            {
                return;
            }

            StaleEffectTimerKeysScratch.Clear();

            foreach (var pair in timers)
            {
                if (now - pair.Value > maxAgeTicks)
                {
                    StaleEffectTimerKeysScratch.Add(pair.Key);
                }
            }

            for (int i = 0; i < StaleEffectTimerKeysScratch.Count; i++)
            {
                timers.Remove(StaleEffectTimerKeysScratch[i]);
            }
        }

        // Called from WardrobeGameComponent.Finalize so abandoned maps and
        // finished games are not pinned by static caches.
        public static void ClearStaticCaches()
        {
            ScanCaches.Clear();
            ApparelCaches.Clear();
            JobResultCache.Clear();
            ExactCandidateCache.Clear();
            ExactCandidateCacheTick = -1;
            ExactDefWearabilityCache.Clear();
            ExactDefWearabilityCacheTick = -1;
            ApparelScoreCache.Clear();
            ApparelScoreCacheTick = -1;
            MapEnvironmentCache.Clear();
            PollutionCacheTick.Clear();
            PollutionCachePercent.Clear();
            ColdEffectOffTick.Clear();
            HeatEffectOffTick.Clear();
            ToxicEffectOffTick.Clear();
            VacuumEffectOffTick.Clear();
            EnvDebugLogSignature.Clear();
            EnvDebugLogTick.Clear();
            NoJobDebugLogTick.Clear();

            WardrobeDisplacedApparelTracker.ClearRecentlyDisplacedApparel();
        }

        public static void InvalidateExactCandidateCache()
        {
            ExactCandidateCache.Clear();
            ExactCandidateCacheTick = -1;
        }

        private static bool IsExactSlotWearable(Pawn target, WardrobeSlot slot)
        {
            if (target == null ||
                slot == null ||
                slot.mode != WardrobeSlotMode.ExactItem ||
                slot.exactApparelDef == null)
            {
                return false;
            }

            int currentTick = Find.TickManager?.TicksGame ?? 0;

            if (ExactDefWearabilityCacheTick != currentTick)
            {
                ExactDefWearabilityCache.Clear();
                ExactDefWearabilityCacheTick = currentTick;
            }

            var cacheKey = (target.thingIDNumber, slot.exactApparelDef.shortHash);

            if (ExactDefWearabilityCache.TryGetValue(cacheKey, out bool wearable))
            {
                return wearable;
            }

            wearable = slot.IsExactDefWearable(target);
            ExactDefWearabilityCache[cacheKey] = wearable;

            return wearable;
        }

        private static Job FindJobFor(
            Pawn worker,
            Thing thing,
            bool issueJob,
            out WardrobeSlot jobSlot)
        {
            jobSlot = null;
            var target = thing as Pawn;

            if (!IsValidTarget(worker, target))
            {
                return null;
            }

            var component = WardrobeGameComponent.Get;

            if (component == null ||
                !component.TryGetSlots(target, out var slots))
            {
                return null;
            }

            if (WardrobeModSettingsExtensions.DebugLoggingEnabled)
            {
                Log.Message(
                    "[Wardrobe] FindJobFor: " +
                    $"worker={worker?.LabelShortCap ?? "null"}, " +
                    $"target={target?.LabelShortCap ?? "null"}, " +
                    $"samePawn={worker == target}, " +
                    $"slotCount={slots?.Count ?? 0}");
            }

            if (component.IsTargetJobPending(target))
            {
                LogDebug($"{target.LabelShortCap} already has a pending wardrobe job.");
                return null;
            }

            if (IsTargetBlockedByPlayerOrder(target))
            {
                LogDebug(
                    $"{target.LabelShortCap} is skipped because it has a player-forced job.");
                return null;
            }

            if (worker == target && target.Downed)
            {
                LogDebug(
                    $"{target.LabelShortCap} is downed and cannot service their own wardrobe.");
                return null;
            }

            if (IsAlreadyBeingDressed(worker, target) ||
                IsReservedByOtherWorker(worker, target))
            {
                return null;
            }

            var mapApparel = GetMapApparel(target.Map);
            var wornApparel = target.apparel.WornApparel;
            var policy = target.outfits?.CurrentApparelPolicy;
            var protectedExactDefs = GetProtectedExactDefs(target);
            WardrobeEnvironmentContext env = GetEnvironmentContext(target);
            LogEnvironmentDebug(target, env, slots);
            var availableExactDefs = GetAvailableExactDefs(
                target,
                worker,
                mapApparel,
                slots,
                policy,
                env);

            for (int i = 0; i < slots.Count; i++)
            {
                var slot = slots[i];

                if (!slot.enabled)
                {
                    continue;
                }

                if (WardrobeModSettingsExtensions.DebugLoggingEnabled)
                {
                    Log.Message(
                        "[Wardrobe] Slot scan: " +
                        $"worker={worker?.LabelShortCap ?? "null"}, " +
                        $"target={target?.LabelShortCap ?? "null"}, " +
                        $"slot={slot.slotName}, " +
                        $"mode={slot.mode}, " +
                        $"allowSelfService={slot.allowSelfService}, " +
                        $"selfServiceBlocked={(!slot.allowSelfService && worker == target)}");
                }

                if (!slot.allowSelfService &&
                    worker == target)
                {
                    continue;
                }

                var removeJob = FindRemoveApparelJob(
                    target,
                    slot,
                    worker,
                    component,
                    mapApparel,
                    wornApparel,
                    policy,
                    protectedExactDefs,
                    availableExactDefs,
                    issueJob,
                    env);

                if (removeJob != null)
                {
                    LogRemoveJob(target, slot, removeJob);
                    return removeJob;
                }
            }

            for (int i = 0; i < slots.Count; i++)
            {
                var slot = slots[i];

                if (!slot.enabled || slot.mode != WardrobeSlotMode.ExactItem)
                {
                    continue;
                }

                if (!IsExactSlotWearable(target, slot))
                {
                    continue;
                }

                if (WardrobeModSettingsExtensions.DebugLoggingEnabled)
                {
                    Log.Message(
                        "[Wardrobe] Slot scan: " +
                        $"worker={worker?.LabelShortCap ?? "null"}, " +
                        $"target={target?.LabelShortCap ?? "null"}, " +
                        $"slot={slot.slotName}, " +
                        $"mode={slot.mode}, " +
                        $"allowSelfService={slot.allowSelfService}, " +
                        $"selfServiceBlocked={(!slot.allowSelfService && worker == target)}");
                }

                if (!slot.allowSelfService &&
                    worker == target)
                {
                    continue;
                }

                var job = FindExactItemJob(
                    target,
                    slot,
                    worker,
                    mapApparel,
                    wornApparel,
                    policy,
                    protectedExactDefs,
                    slots,
                    i,
                    env);

                if (job != null)
                {
                    if (worker == target)
                    {
                        job = MakeSelfWearJob(job);
                    }

                    jobSlot = slot;

                    LogWearJob(target, slot, job);
                    return job;
                }
            }

            for (int i = 0; i < slots.Count; i++)
            {
                var slot = slots[i];

                if (!slot.enabled || slot.mode != WardrobeSlotMode.FullOutfit)
                {
                    continue;
                }

                if (WardrobeModSettingsExtensions.DebugLoggingEnabled)
                {
                    Log.Message(
                        "[Wardrobe] Slot scan: " +
                        $"worker={worker?.LabelShortCap ?? "null"}, " +
                        $"target={target?.LabelShortCap ?? "null"}, " +
                        $"slot={slot.slotName}, " +
                        $"mode={slot.mode}, " +
                        $"allowSelfService={slot.allowSelfService}, " +
                        $"selfServiceBlocked={(!slot.allowSelfService && worker == target)}");
                }

                if (!slot.allowSelfService &&
                    worker == target)
                {
                    continue;
                }

                var job = FindFullOutfitJob(
                    target,
                    slot,
                    worker,
                    mapApparel,
                    slots,
                    wornApparel,
                    policy,
                    protectedExactDefs,
                    availableExactDefs,
                    env);

                if (job != null)
                {
                    if (worker == target)
                    {
                        job = MakeSelfWearJob(job);
                    }

                    jobSlot = slot;

                    LogWearJob(target, slot, job);
                    return job;
                }
            }

            if (WardrobeModSettingsExtensions.DebugLoggingEnabled)
            {
                int enabledSlots = 0;

                for (int i = 0; i < slots.Count; i++)
                {
                    if (slots[i] != null && slots[i].enabled)
                    {
                        enabledSlots++;
                    }
                }

                LogNoJobDebug(target, env, slots, enabledSlots);
            }

            return null;
        }

        private static bool IsTargetBlockedByPlayerOrder(Pawn target)
        {
            return WardrobeModSettingsExtensions.SkipDraftedTargets &&
                   target?.Drafted == true;
        }

        public static bool IsTargetUnavailableForService(Pawn target)
        {
            if (target == null ||
                !target.Spawned ||
                target.Dead ||
                target.Destroyed ||
                target.apparel == null ||
                target.InMentalState)
            {
                return true;
            }

            if (target.jobs?.curDriver?.asleep == true)
            {
                return true;
            }

            HediffDef torporDef = DefDatabase<HediffDef>.GetNamedSilentFail("Torpor");

            if (torporDef != null &&
                target.health?.hediffSet != null &&
                target.health.hediffSet.HasHediff(torporDef))
            {
                return true;
            }

            return false;
        }

        private static bool IsTargetDownedButServiceable(Pawn target)
        {
            if (target == null ||
                !target.Downed ||
                IsTargetUnavailableForService(target))
            {
                return false;
            }

            return true;
        }

        private static bool IsValidTarget(Pawn worker, Pawn target)
        {
            if (IsTargetUnavailableForService(target))
            {
                return false;
            }

            if (target.Downed && !IsTargetDownedButServiceable(target))
            {
                return false;
            }

            if (target.IsColonist ||
                target.IsSlaveOfColony ||
                target.IsPrisonerOfColony)
            {
                return true;
            }

            if (target.IsColonyMech)
            {
                return WardrobeTargetUtility.CanMechWearApparel(target);
            }

            return target.RaceProps.Animal &&
                   target.Faction == Faction.OfPlayer;
        }

        private static bool IsReservedByOtherWorker(Pawn worker, Pawn target)
        {
            var map = target.Map;

            if (map == null)
            {
                return false;
            }

            var reserver = map.reservationManager.FirstRespectedReserver(target, worker);

            if (reserver == null || reserver == worker)
            {
                return false;
            }

            LogDebug($"{target.LabelShortCap} is reserved by {reserver.LabelShortCap}.");
            return true;
        }

        private static bool IsAlreadyBeingDressed(Pawn worker, Pawn target)
        {
            var cache = GetScanCache(target?.Map);

            if (cache == null)
            {
                return false;
            }

            if (cache.DressingTargetIds.Contains(target.thingIDNumber))
            {
                LogDebug($"{target.LabelShortCap} is already being dressed.");
                return true;
            }

            return false;
        }

        private static bool IsAlreadyRemovingApparel(Pawn worker, Apparel apparel)
        {
            var cache = GetScanCache(apparel?.MapHeld);

            if (cache == null)
            {
                return false;
            }

            if (cache.RemovingApparelIds.Contains(apparel.thingIDNumber))
            {
                LogDebug($"{apparel.def.defName} is already being removed.");
                return true;
            }

            return false;
        }

        private static WardrobeJobScanCache GetScanCache(Map map)
        {
            if (map == null)
            {
                return null;
            }

            int currentTick = Find.TickManager?.TicksGame ?? 0;

            if (!ScanCaches.TryGetValue(map, out var cache) ||
                cache.Tick != currentTick)
            {
                cache = BuildScanCache(map, currentTick);
                ScanCaches[map] = cache;
            }

            return cache;
        }

        private static WardrobeJobScanCache BuildScanCache(Map map, int currentTick)
        {
            var cache = new WardrobeJobScanCache
            {
                Tick = currentTick
            };

            var spawnedPawns = map.mapPawns.AllPawnsSpawned;

            for (int i = 0; i < spawnedPawns.Count; i++)
            {
                var pawn = spawnedPawns[i];

                if (pawn?.jobs?.curJob is not Job currentJob)
                {
                    continue;
                }

                if (currentJob.def == JobDefOf.ForceTargetWear &&
                    currentJob.targetA.Thing is Pawn dressingTarget)
                {
                    cache.DressingTargetIds.Add(dressingTarget.thingIDNumber);
                    continue;
                }

                if (currentJob.def == WardrobeJobDefOf.WardrobeAttendant_SelfWearApparel &&
                    currentJob.targetA.Thing is Pawn selfDressingTarget)
                {
                    cache.DressingTargetIds.Add(selfDressingTarget.thingIDNumber);
                    continue;
                }

                if (currentJob.def == WardrobeJobDefOf.WardrobeAttendant_RemoveApparel)
                {
                    if (currentJob.targetB.Thing is Apparel primaryApparel)
                    {
                        cache.RemovingApparelIds.Add(primaryApparel.thingIDNumber);
                    }

                    if (currentJob.targetQueueB != null)
                    {
                        for (int j = 0; j < currentJob.targetQueueB.Count; j++)
                        {
                            if (currentJob.targetQueueB[j].Thing is Apparel additionalApparel)
                            {
                                cache.RemovingApparelIds.Add(additionalApparel.thingIDNumber);
                            }
                        }
                    }
                }
            }

            return cache;
        }

        private static Job FindRemoveApparelJob(
            Pawn target,
            WardrobeSlot slot,
            Pawn worker,
            WardrobeGameComponent component,
            List<Thing> mapApparel,
            List<Apparel> wornApparel,
            ApparelPolicy policy,
            HashSet<ThingDef> protectedExactDefs,
            List<ThingDef> availableExactDefs,
            bool issueJob,
            WardrobeEnvironmentContext env)
        {
            if (!slot.useDurabilityThreshold || !slot.removeAtDurabilityThreshold)
            {
                return null;
            }

            if (slot.mode == WardrobeSlotMode.ExactItem &&
                !IsExactSlotWearable(target, slot))
            {
                return null;
            }

            Job job = null;

            for (int i = 0; i < wornApparel.Count; i++)
            {
                var worn = wornApparel[i];

                if (worn == null ||
                    worn.def == null ||
                    worn.MaxHitPoints <= 0 ||
                    !IsRemovalCandidate(worn, slot))
                {
                    continue;
                }

                if (IsApparelLocked(target, worn) &&
                    !slot.allowWorkerRemoveLocked)
                {
                    continue;
                }

                bool isProtectedExact = protectedExactDefs.Contains(worn.def);
                bool isRequiredExactApparel =
                    slot.mode == WardrobeSlotMode.ExactItem &&
                    worn.def == slot.exactApparelDef;

                if (isProtectedExact && !isRequiredExactApparel)
                {
                    continue;
                }

                if (slot.autoEnvironment &&
                    slot.blockRemovalInDanger &&
                    HasActiveMaintenance(slot, env))
                {
                    LogDebug(
                        $"Removal of {worn.def.defName} suppressed for {target.LabelShortCap}: " +
                        $"maintenance={GetMaintenanceMode(slot, env)}, blockRemovalInDanger=Y.");
                    continue;
                }

                if (HasSuitableReplacement(
                    target,
                    slot,
                    worker,
                    mapApparel,
                    wornApparel,
                    worn,
                    policy,
                    protectedExactDefs,
                    availableExactDefs,
                    null))
                {
                    continue;
                }

                if (component.IsRemovalPending(worn))
                {
                    LogDebug($"{worn.def.defName} already has a pending removal job.");
                    continue;
                }

                if (IsAlreadyRemovingApparel(worker, worn))
                {
                    continue;
                }

                if (job == null)
                {
                    job = JobMaker.MakeJob(
                        WardrobeJobDefOf.WardrobeAttendant_RemoveApparel,
                        target,
                        worn);

                    if (!issueJob)
                    {
                        return job;
                    }

                    continue;
                }

                job.targetQueueB ??= new List<LocalTargetInfo>();
                job.targetQueueB.Add(worn);
            }

            return job;
        }

        public static bool IsApparelLocked(Pawn target, Apparel apparel)
        {
            return target?.outfits?.forcedHandler != null &&
                   target.outfits.forcedHandler.IsForced(apparel);
        }

        private static void ResolveHediffDefs()
        {
            if (HediffDefsResolved)
            {
                return;
            }

            HypothermiaDef = DefDatabase<HediffDef>.GetNamedSilentFail("Hypothermia");
            HeatstrokeDef = DefDatabase<HediffDef>.GetNamedSilentFail("Heatstroke");
            ToxicBuildupDef = DefDatabase<HediffDef>.GetNamedSilentFail("ToxicBuildup");
            VacuumExposureDef = DefDatabase<HediffDef>.GetNamedSilentFail("VacuumExposure");

            HediffDefsResolved = true;
        }

        private static bool HasHediffAboveInitialStage(Pawn pawn, HediffDef def)
        {
            if (pawn?.health?.hediffSet == null || def == null)
            {
                return false;
            }

            Hediff hediff = pawn.health.hediffSet.GetFirstHediffOfDef(def);

            return hediff != null && hediff.CurStageIndex > 0;
        }

        private static bool HasAnyHediff(Pawn pawn, HediffDef def)
        {
            if (pawn?.health?.hediffSet == null || def == null)
            {
                return false;
            }

            return pawn.health.hediffSet.HasHediff(def);
        }

        private static bool UpdateHazardWithOffDelay(
            Dictionary<int, int> lastActiveTicks,
            int pawnId,
            bool active,
            int delayTicks,
            int now)
        {
            if (active)
            {
                lastActiveTicks[pawnId] = now;
                return true;
            }

            if (!lastActiveTicks.TryGetValue(pawnId, out int lastActiveTick))
            {
                return false;
            }

            if (now - lastActiveTick >= delayTicks)
            {
                lastActiveTicks.Remove(pawnId);
                return false;
            }

            return true;
        }

        private static float GetPollutionPercent(Map map, int now)
        {
            if (!ModsConfig.BiotechActive || map?.pollutionGrid == null)
            {
                return 0f;
            }

            if (PollutionCacheTick.TryGetValue(map, out int tick) &&
                now - tick < PollutionCacheTicks &&
                PollutionCachePercent.TryGetValue(map, out float cached))
            {
                return cached;
            }

            float percent = map.pollutionGrid.TotalPollutionPercent;
            PollutionCacheTick[map] = now;
            PollutionCachePercent[map] = percent;

            return percent;
        }

        private static WardrobeMapEnvironment GetMapEnvironment(Map map, int now)
        {
            if (map == null)
            {
                return null;
            }

            if (MapEnvironmentCache.TryGetValue(map, out WardrobeMapEnvironment cached) &&
                cached != null &&
                now - cached.Tick < EnvironmentCacheTicks)
            {
                return cached;
            }

            bool previousPollutionDanger = cached?.PollutionDanger ?? false;
            float pollutionPercent = GetPollutionPercent(map, now);

            bool pollutionDanger = pollutionPercent >= PollutionOnPercent
                ? true
                : pollutionPercent <= PollutionOffPercent
                    ? false
                    : previousPollutionDanger;

            cached = new WardrobeMapEnvironment
            {
                Tick = now,
                OutdoorTemp = map.mapTemperature?.OutdoorTemp ?? 0f,
                ToxicFallout = map.gameConditionManager != null &&
                    map.gameConditionManager.ConditionIsActive(GameConditionDefOf.ToxicFallout),
                ToxicRain = map.weatherManager?.curWeather?.doToxicBuildup == true,
                VacuumMap = ModsConfig.OdysseyActive && map.Biome?.inVacuum == true,
                PollutionPercent = pollutionPercent,
                PollutionDanger = pollutionDanger
            };

            MapEnvironmentCache[map] = cached;
            return cached;
        }

        private static WardrobeEnvironmentContext GetEnvironmentContext(Pawn pawn)
        {
            Map map = pawn?.Map;

            if (map == null)
            {
                return null;
            }

            int now = Find.TickManager?.TicksGame ?? 0;
            int pawnId = pawn.thingIDNumber;
            WardrobeMapEnvironment mapEnv = GetMapEnvironment(map, now);

            if (mapEnv == null)
            {
                return null;
            }

            ResolveHediffDefs();

            float comfortMin = pawn.GetStatValue(StatDefOf.ComfyTemperatureMin);
            float comfortMax = pawn.GetStatValue(StatDefOf.ComfyTemperatureMax);

            float coldDeficit = comfortMin - mapEnv.OutdoorTemp;
            float heatDeficit = mapEnv.OutdoorTemp - comfortMax;

            bool coldByTemp = coldDeficit >= -TemperatureHazardDeficit;
            bool heatByTemp = heatDeficit >= -TemperatureHazardDeficit;

            bool coldEffectNow = HasHediffAboveInitialStage(pawn, HypothermiaDef);
            bool heatEffectNow = HasHediffAboveInitialStage(pawn, HeatstrokeDef);
            bool toxEffectNow = HasHediffAboveInitialStage(pawn, ToxicBuildupDef);
            bool vacEffectNow = ModsConfig.OdysseyActive &&
                HasAnyHediff(pawn, VacuumExposureDef);

            bool coldEffectActive = UpdateHazardWithOffDelay(
                ColdEffectOffTick,
                pawnId,
                coldEffectNow,
                TemperatureHazardOffDelayTicks,
                now);

            bool heatEffectActive = UpdateHazardWithOffDelay(
                HeatEffectOffTick,
                pawnId,
                heatEffectNow,
                TemperatureHazardOffDelayTicks,
                now);

            bool toxEffectActive = UpdateHazardWithOffDelay(
                ToxicEffectOffTick,
                pawnId,
                toxEffectNow,
                ToxicityHazardOffDelayTicks,
                now);

            bool vacEffectActive = UpdateHazardWithOffDelay(
                VacuumEffectOffTick,
                pawnId,
                vacEffectNow,
                VacuumHazardOffDelayTicks,
                now);

            bool temperatureEffectActive = coldEffectActive || heatEffectActive;

            bool toxicDanger = mapEnv.ToxicFallout ||
                               mapEnv.ToxicRain ||
                               mapEnv.PollutionDanger;

            bool vacuumDanger = mapEnv.VacuumMap;

            float toxResistance = pawn.GetStatValue(StatDefOf.ToxicEnvironmentResistance);
            float vacResistance = pawn.GetStatValue(StatDefOf.VacuumResistance);

            bool coldProtection = coldByTemp || coldEffectActive;
            bool heatProtection = heatByTemp || heatEffectActive;

            bool toxicProtection =
                !temperatureEffectActive &&
                (toxicDanger || toxEffectActive) &&
                toxResistance < 1f;

            bool vacuumProtection =
                (vacuumDanger || vacEffectActive) &&
                vacResistance < 1f;

            int signature = 0;
            signature |= mapEnv.ToxicFallout ? 1 : 0;
            signature |= mapEnv.ToxicRain ? 2 : 0;
            signature |= mapEnv.VacuumMap ? 4 : 0;
            signature |= toxicProtection ? 8 : 0;
            signature |= vacuumProtection ? 16 : 0;
            signature |= coldProtection ? 32 : 0;
            signature |= heatProtection ? 64 : 0;
            signature |= coldEffectActive ? 128 : 0;
            signature |= heatEffectActive ? 256 : 0;
            signature |= toxEffectActive ? 512 : 0;
            signature |= vacEffectActive ? 1024 : 0;
            signature |= toxicDanger ? 2048 : 0;
            signature |= vacuumDanger ? 4096 : 0;
            signature |= temperatureEffectActive ? 8192 : 0;
            signature |= ((int)(mapEnv.OutdoorTemp * 10f)) << 14;

            return new WardrobeEnvironmentContext
            {
                Tick = now,
                OutdoorTemp = mapEnv.OutdoorTemp,
                PollutionPercent = mapEnv.PollutionPercent,
                ToxicFallout = mapEnv.ToxicFallout,
                ToxicRain = mapEnv.ToxicRain,
                VacuumMap = mapEnv.VacuumMap,
                ColdHazard = coldProtection,
                HeatHazard = heatProtection,
                ToxicityHazard = toxicProtection,
                VacuumHazard = vacuumProtection,
                ColdEffect = coldEffectActive,
                HeatEffect = heatEffectActive,
                ToxicityEffect = toxEffectActive && toxResistance < 1f,
                VacuumEffect = vacEffectActive && vacResistance < 1f,
                TemperatureEffectActive = temperatureEffectActive,
                ToxicDanger = toxicDanger,
                VacuumDanger = vacuumDanger,
                ComfortMin = comfortMin,
                ComfortMax = comfortMax,
                VacuumResistance = vacResistance,
                ToxicResistance = toxResistance,
                Signature = signature
            };
        }

        private static Apparel FindWornExact(
            List<Apparel> wornApparel,
            ThingDef exactDef)
        {
            if (wornApparel == null || exactDef == null)
            {
                return null;
            }

            for (int i = 0; i < wornApparel.Count; i++)
            {
                Apparel worn = wornApparel[i];

                if (worn != null && worn.def == exactDef)
                {
                    return worn;
                }
            }

            return null;
        }

        private static WardrobeMaintenanceMode GetMaintenanceMode(
    WardrobeSlot slot,
    WardrobeEnvironmentContext env)
        {
            if (slot == null || !slot.autoEnvironment || env == null)
            {
                return WardrobeMaintenanceMode.None;
            }

            if (env.VacuumDanger && !env.VacuumHazard)
            {
                return WardrobeMaintenanceMode.Vacuum;
            }

            if (env.ToxicDanger &&
                !env.VacuumDanger &&
                !env.TemperatureEffectActive &&
                !env.ToxicityHazard)
            {
                return WardrobeMaintenanceMode.Toxic;
            }

            if (!env.VacuumDanger &&
                !env.ToxicDanger &&
                !env.ColdHazard &&
                !env.HeatHazard)
            {
                return WardrobeMaintenanceMode.Comfort;
            }

            return WardrobeMaintenanceMode.None;
        }

        private static bool HasActiveMaintenance(
            WardrobeSlot slot,
            WardrobeEnvironmentContext env)
        {
            return GetMaintenanceMode(slot, env) != WardrobeMaintenanceMode.None;
        }

        private static bool PassesAutoEnvironmentCandidateFilter(
            Pawn target,
            WardrobeSlot slot,
            Apparel candidate,
            List<Apparel> wornApparel,
            WardrobeEnvironmentContext env)
        {
            if (target == null ||
                slot == null ||
                !slot.autoEnvironment ||
                env == null ||
                candidate?.def?.apparel == null)
            {
                return true;
            }

            WardrobeMaintenanceMode mode = GetMaintenanceMode(slot, env);

            if (mode == WardrobeMaintenanceMode.None)
            {
                return true;
            }

            int wornCount = wornApparel?.Count ?? 0;
            bool candidateAlreadyWorn = wornApparel != null && wornApparel.Contains(candidate);

            if (mode == WardrobeMaintenanceMode.Vacuum)
            {
                float projected = env.VacuumResistance;

                for (int i = 0; i < wornCount; i++)
                {
                    Apparel worn = wornApparel[i];

                    if (worn == null ||
                        worn == candidate ||
                        worn.Destroyed ||
                        worn.def == null ||
                        ApparelUtility.CanWearTogether(
                            candidate.def,
                            worn.def,
                            target.RaceProps.body))
                    {
                        continue;
                    }

                    projected -= GetEquippedStatOffset(
                        worn,
                        StatDefOf.VacuumResistance);
                }

                if (!candidateAlreadyWorn)
                {
                    projected += GetEquippedStatOffset(
                        candidate,
                        StatDefOf.VacuumResistance);
                }

                return projected >= 1f;
            }

            if (mode == WardrobeMaintenanceMode.Toxic)
            {
                float projected = env.ToxicResistance;

                for (int i = 0; i < wornCount; i++)
                {
                    Apparel worn = wornApparel[i];

                    if (worn == null ||
                        worn == candidate ||
                        worn.Destroyed ||
                        worn.def == null ||
                        ApparelUtility.CanWearTogether(
                            candidate.def,
                            worn.def,
                            target.RaceProps.body))
                    {
                        continue;
                    }

                    projected -= GetEquippedStatOffset(
                        worn,
                        StatDefOf.ToxicEnvironmentResistance);
                }

                if (!candidateAlreadyWorn)
                {
                    projected += GetEquippedStatOffset(
                        candidate,
                        StatDefOf.ToxicEnvironmentResistance);
                }

                return projected >= 1f;
            }

            float projectedMin = env.ComfortMin;
            float projectedMax = env.ComfortMax;

            for (int i = 0; i < wornCount; i++)
            {
                Apparel worn = wornApparel[i];

                if (worn == null ||
                    worn == candidate ||
                    worn.Destroyed ||
                    worn.def == null ||
                    ApparelUtility.CanWearTogether(
                        candidate.def,
                        worn.def,
                        target.RaceProps.body))
                {
                    continue;
                }

                projectedMin += GetColdInsulationBenefit(worn);
                projectedMax -= worn.GetStatValue(StatDefOf.Insulation_Heat);
            }

            if (!candidateAlreadyWorn)
            {
                projectedMin -= GetColdInsulationBenefit(candidate);
                projectedMax += candidate.GetStatValue(StatDefOf.Insulation_Heat);
            }

            float coldDeficit = projectedMin - env.OutdoorTemp;
            float heatDeficit = env.OutdoorTemp - projectedMax;

            return coldDeficit < -AutoComfortMargin &&
                   heatDeficit < -AutoComfortMargin;
        }

        public static bool TryGetSelfWearSlot(Pawn target, Apparel apparel, out WardrobeSlot slot)
        {
            slot = null;

            if (target == null ||
                apparel == null ||
                target.Downed)
            {
                return false;
            }

            WardrobeGameComponent component = WardrobeGameComponent.Get;

            if (component == null || !component.TryGetSlots(target, out List<WardrobeSlot> slots))
            {
                return false;
            }

            List<Thing> mapApparel = GetMapApparel(target.Map);
            List<Apparel> wornApparel = target.apparel.WornApparel;
            ApparelPolicy policy = target.outfits?.CurrentApparelPolicy;
            HashSet<ThingDef> protectedExactDefs = GetProtectedExactDefs(target);
            WardrobeEnvironmentContext env = GetEnvironmentContext(target);
            List<ThingDef> availableExactDefs = GetAvailableExactDefs(
                target,
                target,
                mapApparel,
                slots,
                policy,
                env);

            for (int i = 0; i < slots.Count; i++)
            {
                WardrobeSlot candidateSlot = slots[i];

                if (candidateSlot == null || !candidateSlot.enabled)
                {
                    continue;
                }

                if (candidateSlot.mode == WardrobeSlotMode.ExactItem)
                {
                    if (apparel.def == candidateSlot.exactApparelDef &&
                        CanUseExactCandidate(
                        target,
                        candidateSlot,
                        apparel,
                        wornApparel,
                        protectedExactDefs,
                        slots,
                        i,
                        env))
                    {
                        slot = candidateSlot;
                        return true;
                    }

                    continue;
                }

                if (candidateSlot.mode == WardrobeSlotMode.FullOutfit &&
                    candidateSlot.AllowsApparel(apparel) &&
                    candidateSlot.AllowsCorpseApparel(apparel) &&
                    CanUseFullOutfitCandidate(
                        target,
                        candidateSlot,
                        apparel,
                        wornApparel,
                        protectedExactDefs,
                        availableExactDefs,
                        env))
                {
                    slot = candidateSlot;
                    return true;
                }
            }

            return false;
        }

        public static bool IsRemovalStillValid(
            Pawn target,
            Apparel apparel,
            Pawn worker)
        {
            if (target == null ||
                apparel == null ||
                worker == null ||
                apparel.Destroyed ||
                !target.Spawned ||
                target.Dead ||
                target.apparel == null ||
                apparel.Wearer != target)
            {
                return false;
            }

            if (IsTargetUnavailableForService(target))
            {
                return false;
            }

            WardrobeGameComponent component = WardrobeGameComponent.Get;

            if (component == null ||
                !component.TryGetSlots(target, out var slots))
            {
                return false;
            }

            List<Thing> mapApparel = GetMapApparel(target.Map);
            List<Apparel> wornApparel = target.apparel.WornApparel;
            ApparelPolicy policy = target.outfits?.CurrentApparelPolicy;
            HashSet<ThingDef> protectedExactDefs = GetProtectedExactDefs(target);
            WardrobeEnvironmentContext env = GetEnvironmentContext(target);
            List<ThingDef> availableExactDefs = GetAvailableExactDefs(
                target,
                worker,
                mapApparel,
                slots,
                policy,
                env);

            for (int i = 0; i < slots.Count; i++)
            {
                WardrobeSlot slot = slots[i];

                if (slot == null ||
                    !slot.enabled ||
                    !slot.removeAtDurabilityThreshold ||
                    (slot.mode == WardrobeSlotMode.ExactItem &&
                     !IsExactSlotWearable(target, slot)) ||
                    !IsRemovalCandidate(apparel, slot))
                {
                    continue;
                }

                bool isProtectedExact = protectedExactDefs.Contains(apparel.def);
                bool isRequiredExactApparel =
                    slot.mode == WardrobeSlotMode.ExactItem &&
                    apparel.def == slot.exactApparelDef;

                if (isProtectedExact && !isRequiredExactApparel)
                {
                    continue;
                }

                if (slot.autoEnvironment &&
                    slot.blockRemovalInDanger &&
                    HasActiveMaintenance(slot, env))
                {
                    continue;
                }

                if (HasSuitableReplacement(
                    target,
                    slot,
                    worker,
                    mapApparel,
                    wornApparel,
                    apparel,
                    policy,
                    protectedExactDefs,
                    availableExactDefs,
                    null))
                {
                    continue;
                }

                return true;
            }

            return false;
        }

        private static bool CanUseExactCandidate(
            Pawn target,
            WardrobeSlot slot,
            Apparel candidate,
            List<Apparel> wornApparel,
            HashSet<ThingDef> protectedExactDefs,
            List<WardrobeSlot> slots,
            int slotIndex,
            WardrobeEnvironmentContext env = null)
        {
            if (target?.RaceProps?.body == null ||
                slot == null ||
                candidate == null ||
                candidate.Destroyed ||
                candidate.def?.apparel == null)
            {
                return false;
            }

            if (candidate.def != slot.exactApparelDef ||
                !slot.AllowsApparel(candidate) ||
                !slot.AllowsCorpseApparel(candidate))
            {
                return false;
            }

            if (env != null &&
                !PassesAutoEnvironmentCandidateFilter(
                    target,
                    slot,
                    candidate,
                    wornApparel,
                    env))
            {
                return false;
            }

            int wornCount = wornApparel?.Count ?? 0;

            for (int i = 0; i < wornCount; i++)
            {
                Apparel worn = wornApparel[i];

                if (worn == null ||
                    worn.Destroyed ||
                    worn.def == null ||
                    worn == candidate)
                {
                    continue;
                }

                if (worn.def == candidate.def)
                {
                    continue;
                }

                if (ApparelUtility.CanWearTogether(
                        candidate.def,
                        worn.def,
                        target.RaceProps.body))
                {
                    continue;
                }

                if (IsApparelLocked(target, worn) &&
                    !slot.allowWorkerRemoveLocked)
                {
                    return false;
                }

                if (protectedExactDefs.Contains(worn.def))
                {
                    if (!TryGetExactSlotIndex(
                            target,
                            slots,
                            worn.def,
                            out int ownerIndex))
                    {
                        return false;
                    }

                    if (ownerIndex < slotIndex)
                    {
                        return false;
                    }

                    if (ownerIndex > slotIndex)
                    {
                        continue;
                    }
                }
            }

            return true;
        }

        public static bool IsWearStillValid(
            Pawn target,
            Apparel apparel,
            Pawn worker)
        {
            if (target == null ||
                apparel == null ||
                worker == null ||
                apparel.Destroyed ||
                apparel.IsBurning() ||
                apparel.IsForbidden(worker) ||
                !target.Spawned ||
                target.Dead ||
                target.apparel == null ||
                target.apparel.WornApparel.Contains(apparel) ||
                !CanTargetWear(apparel, target))
            {
                LogWearValidationFailure(
                    target,
                    apparel,
                    "basic availability or wearability");
                return false;
            }

            if (IsTargetUnavailableForService(target))
            {
                LogWearValidationFailure(
                    target,
                    apparel,
                    "target is unavailable for service");
                return false;
            }

            WardrobeGameComponent component = WardrobeGameComponent.Get;

            if (component == null ||
                !component.TryGetSlots(target, out var slots))
            {
                LogWearValidationFailure(
                    target,
                    apparel,
                    "wardrobe component or slots");
                return false;
            }

            List<Thing> mapApparel = GetMapApparel(target.Map);
            List<Apparel> wornApparel = target.apparel.WornApparel;
            ApparelPolicy policy = target.outfits?.CurrentApparelPolicy;
            HashSet<ThingDef> protectedExactDefs = GetProtectedExactDefs(target);

            List<ThingDef> availableExactDefs = GetAvailableExactDefs(
                target,
                worker,
                mapApparel,
                slots,
                policy);

            if (policy != null && !policy.filter.Allows(apparel))
            {
                LogWearValidationFailure(
                    target,
                    apparel,
                    "apparel policy");
                return false;
            }

            for (int i = 0; i < slots.Count; i++)
            {
                WardrobeSlot slot = slots[i];

                if (slot == null || !slot.enabled)
                {
                    continue;
                }

                if (slot.mode == WardrobeSlotMode.ExactItem)
                {
                    if (apparel.def != slot.exactApparelDef ||
                        !slot.AllowsApparel(apparel) ||
                        !slot.AllowsCorpseApparel(apparel))
                    {
                        continue;
                    }

                    if (CanUseExactCandidate(
                        target,
                        slot,
                        apparel,
                        wornApparel,
                        protectedExactDefs,
                        slots,
                        i))
                    {
                        return true;
                    }

                    LogWearValidationFailure(
                        target,
                        apparel,
                        "exact item candidate",
                        slot);
                    continue;
                }

                if (!slot.AllowsApparel(apparel) ||
                    !slot.AllowsCorpseApparel(apparel))
                {
                    continue;
                }

                if (CanUseFullOutfitCandidate(
                        target,
                        slot,
                        apparel,
                        wornApparel,
                        protectedExactDefs,
                        availableExactDefs))
                {
                    return true;
                }

                LogWearValidationFailure(
                    target,
                    apparel,
                    "full outfit candidate",
                    slot);
            }

            return false;
        }

        public static bool IsWearStillHighestPriority(
            Pawn target,
            Apparel apparel,
            Pawn worker,
            int issuedSlotOrderVersion)
        {
            if (target == null ||
                apparel == null ||
                worker == null ||
                apparel.Destroyed ||
                target.apparel == null)
            {
                return true;
            }

            WardrobeEnvironmentContext env = GetEnvironmentContext(target);

            WardrobeGameComponent component = WardrobeGameComponent.Get;

            if (component == null ||
                !component.TryGetSlots(target, out List<WardrobeSlot> slots))
            {
                return true;
            }

            int currentSlotOrderVersion = component.GetSlotOrderVersion(target);

            if (currentSlotOrderVersion == issuedSlotOrderVersion)
            {
                return true;
            }

            List<Thing> mapApparel = GetMapApparel(target.Map);
            List<Apparel> wornApparel = target.apparel.WornApparel;
            ApparelPolicy policy = target.outfits?.CurrentApparelPolicy;
            HashSet<ThingDef> protectedExactDefs = GetProtectedExactDefs(target);
            List<ThingDef> availableExactDefs = GetAvailableExactDefs(
                target,
                worker,
                mapApparel,
                slots,
                policy);

            bool hasExactOwner = TryGetExactSlotIndex(
                target,
                slots,
                apparel.def,
                out int ownerIndex);

            for (int i = 0; i < slots.Count; i++)
            {
                WardrobeSlot slot = slots[i];

                if (slot == null ||
                    !slot.enabled ||
                    slot.mode != WardrobeSlotMode.ExactItem ||
                    !IsExactSlotWearable(target, slot))
                {
                    continue;
                }

                Apparel exactCandidate = GetCachedExactCandidate(
                    target,
                    slot,
                    worker,
                    mapApparel,
                    wornApparel,
                    policy,
                    protectedExactDefs,
                    slots,
                    i,
                    env);

                if (exactCandidate != null &&
                    !ApparelUtility.CanWearTogether(
                        apparel.def,
                        exactCandidate.def,
                        target.RaceProps.body))
                {
                    bool candidateCanDisplaceApparel =
                        hasExactOwner &&
                        i < ownerIndex;

                    if (candidateCanDisplaceApparel)
                    {
                        return false;
                    }
                }

                if (apparel.def == slot.exactApparelDef &&
                    CanUseExactCandidate(
                        target,
                        slot,
                        apparel,
                        wornApparel,
                        protectedExactDefs,
                        slots,
                        i))
                {
                    return true;
                }
            }

            bool fullOutfitConflict = false;

            for (int i = 0; i < slots.Count; i++)
            {
                WardrobeSlot slot = slots[i];

                if (slot == null ||
                    !slot.enabled ||
                    slot.mode != WardrobeSlotMode.FullOutfit)
                {
                    continue;
                }

                List<Apparel> candidates = FindAllApparel(
                    target,
                    slot,
                    worker,
                    mapApparel,
                    AllApparelLayers,
                    policy);

                Apparel bestCandidate = null;
                int candidateCount = candidates.Count;

                for (int j = 0; j < candidateCount; j++)
                {
                    Apparel candidate = candidates[j];

                    if (!CanUseFullOutfitCandidate(
                            target,
                            slot,
                            candidate,
                            wornApparel,
                            protectedExactDefs,
                            availableExactDefs))
                    {
                        continue;
                    }

                    if (bestCandidate == null ||
                        CompareApparel(candidate, bestCandidate, slot, env) > 0)
                    {
                        bestCandidate = candidate;
                    }
                }

                if (bestCandidate == null)
                {
                    continue;
                }

                if (CanUseFullOutfitCandidate(
                        target,
                        slot,
                        apparel,
                        wornApparel,
                        protectedExactDefs,
                        availableExactDefs))
                {
                    return true;
                }

                if (!ApparelUtility.CanWearTogether(
                        apparel.def,
                        bestCandidate.def,
                        target.RaceProps.body))
                {
                    fullOutfitConflict = true;
                }
            }

            return !fullOutfitConflict;
        }

        private static void LogWearValidationFailure(
            Pawn target,
            Apparel apparel,
            string reason,
            WardrobeSlot slot = null)
        {
            if (!WardrobeModSettingsExtensions.DebugLoggingEnabled)
            {
                return;
            }

            string slotInfo = slot == null
                ? "slot=null"
                : $"slot={slot.slotName}, " +
                  $"allowCorpse={slot.allowCorpseApparel}, " +
                  $"onlyCorpse={slot.onlyCorpseApparel}";

            Log.Message(
                $"[Wardrobe] Wear validation failed for " +
                $"{target?.LabelShortCap ?? "null"}: " +
                $"{apparel?.def?.defName ?? "null"}, " +
                $"reason={reason}, " +
                $"wornByCorpse={apparel?.WornByCorpse ?? false}, " +
                slotInfo);
        }

        private static bool HasSuitableReplacement(
            Pawn target,
            WardrobeSlot slot,
            Pawn worker,
            List<Thing> mapApparel,
            List<Apparel> wornApparel,
            Apparel worn,
            ApparelPolicy policy,
            HashSet<ThingDef> protectedExactDefs,
            List<ThingDef> availableExactDefs,
            WardrobeEnvironmentContext env)
        {
            if (target == null ||
                slot == null ||
                worn == null ||
                protectedExactDefs == null ||
                availableExactDefs == null)
            {
                return false;
            }

            WardrobeGameComponent component = WardrobeGameComponent.Get;

            if (component == null ||
                !component.TryGetSlots(target, out List<WardrobeSlot> slots))
            {
                return false;
            }

            int slotIndex = slots.IndexOf(slot);

            if (slot.mode == WardrobeSlotMode.ExactItem)
            {
                if (slotIndex < 0)
                {
                    return false;
                }

                Apparel exactCandidate = GetCachedExactCandidate(
                    target,
                    slot,
                    worker,
                    mapApparel,
                    wornApparel,
                    policy,
                    protectedExactDefs,
                    slots,
                    slotIndex,
                    env);

                return exactCandidate != null &&
                       exactCandidate != worn &&
                       exactCandidate.def == worn.def;
            }

            List<Apparel> candidates = FindAllApparel(
                target,
                slot,
                worker,
                mapApparel,
                AllApparelLayers,
                policy);

            if (candidates.Count == 0)
            {
                return false;
            }

            int count = candidates.Count;

            for (int i = 0; i < count; i++)
            {
                Apparel candidate = candidates[i];

                if (candidate == worn ||
                    ApparelUtility.CanWearTogether(
                        candidate.def,
                        worn.def,
                        target.RaceProps.body))
                {
                    continue;
                }

                if (CanUseFullOutfitReplacementCandidate(
                        target,
                        slot,
                        candidate,
                        worn,
                        wornApparel,
                        protectedExactDefs,
                        availableExactDefs,
                        env))
                {
                    return true;
                }
            }

            return false;
        }

        private static Job FindExactItemJob(
            Pawn target,
            WardrobeSlot slot,
            Pawn worker,
            List<Thing> mapApparel,
            List<Apparel> wornApparel,
            ApparelPolicy policy,
            HashSet<ThingDef> protectedExactDefs,
            List<WardrobeSlot> slots,
            int slotIndex,
            WardrobeEnvironmentContext env)
        {
            Apparel candidate = GetCachedExactCandidate(
                target, slot, worker, mapApparel, wornApparel, policy,
                protectedExactDefs, slots, slotIndex, env);

            if (WardrobeModSettingsExtensions.DebugLoggingEnabled)
            {
                Log.Message(
                    $"[Wardrobe] Exact item scan: " +
                    $"target={target.LabelShortCap}, " +
                    $"slot={slot.slotName}, " +
                    $"candidate={(candidate != null ? candidate.def.defName : "null")}");
            }

            return candidate != null
                ? JobMaker.MakeJob(JobDefOf.ForceTargetWear, target, candidate)
                : null;
        }

        private static int GetWornSignature(List<Apparel> wornApparel)
        {
            int signature = 17;
            int count = wornApparel?.Count ?? 0;

            for (int i = 0; i < count; i++)
            {
                Apparel worn = wornApparel[i];

                if (worn == null)
                {
                    signature = signature * 31 + 1;
                    continue;
                }

                signature = signature * 31 + worn.thingIDNumber;
            }

            return signature;
        }

        private static Apparel GetCachedExactCandidate(
            Pawn target,
            WardrobeSlot slot,
            Pawn worker,
            List<Thing> mapApparel,
            List<Apparel> wornApparel,
            ApparelPolicy policy,
            HashSet<ThingDef> protectedExactDefs,
            List<WardrobeSlot> slots,
            int slotIndex,
            WardrobeEnvironmentContext env)
        {
            int currentTick = Find.TickManager?.TicksGame ?? 0;

            if (ExactCandidateCacheTick != currentTick)
            {
                ExactCandidateCache.Clear();
                ExactCandidateCacheTick = currentTick;
            }

            var key = (
                worker.thingIDNumber,
                target.thingIDNumber,
                slot,
                env?.Signature ?? 0,
                GetWornSignature(wornApparel));

            if (ExactCandidateCache.TryGetValue(key, out Apparel cached))
            {
                return cached;
            }

            Apparel candidate = FindExactCandidate(
                target,
                slot,
                worker,
                mapApparel,
                wornApparel,
                policy,
                protectedExactDefs,
                slots,
                slotIndex,
                env);

            ExactCandidateCache[key] = candidate;

            return candidate;
        }

        private static Apparel FindExactCandidate(
            Pawn target,
            WardrobeSlot slot,
            Pawn worker,
            List<Thing> mapApparel,
            List<Apparel> wornApparel,
            ApparelPolicy policy,
            HashSet<ThingDef> protectedExactDefs,
            List<WardrobeSlot> slots,
            int slotIndex,
            WardrobeEnvironmentContext env)
        {
            if (target?.RaceProps?.body == null ||
                slot?.exactApparelDef?.apparel == null)
            {
                return null;
            }

            Apparel candidate = FindBestApparel(
                target,
                slot,
                worker,
                mapApparel,
                slot.exactApparelDef.apparel.layers,
                policy,
                env);

            if (candidate == null ||
                candidate.def != slot.exactApparelDef)
            {
                return null;
            }

            if (!PassesAutoEnvironmentCandidateFilter(
                    target,
                    slot,
                    candidate,
                    wornApparel,
                    env))
            {
                return null;
            }

            if (!NeedsExactReplacement(
                    slot,
                    wornApparel,
                    candidate,
                    env))
            {
                return null;
            }

            int count = wornApparel.Count;

            for (int i = 0; i < count; i++)
            {
                Apparel worn = wornApparel[i];

                if (worn == null || worn.Destroyed || worn.def == null ||
                    worn.def == candidate.def)
                {
                    continue;
                }

                if (ApparelUtility.CanWearTogether(
                        candidate.def, worn.def, target.RaceProps.body))
                {
                    continue;
                }

                if (IsApparelLocked(target, worn) &&
                    !slot.allowWorkerRemoveLocked)
                {
                    return null;
                }

                if (protectedExactDefs.Contains(worn.def))
                {
                    if (!TryGetExactSlotIndex(
                            target,
                            slots,
                            worn.def,
                            out int ownerIndex))
                    {
                        return null;
                    }

                    if (ownerIndex < slotIndex)
                    {
                        return null;
                    }

                    if (ownerIndex > slotIndex)
                    {
                        continue;
                    }
                }
            }

            return candidate;
        }

        private static Job FindFullOutfitJob(
            Pawn target,
            WardrobeSlot slot,
            Pawn worker,
            List<Thing> mapApparel,
            List<WardrobeSlot> slots,
            List<Apparel> wornApparel,
            ApparelPolicy policy,
            HashSet<ThingDef> protectedExactDefs,
            List<ThingDef> availableExactDefs,
            WardrobeEnvironmentContext env)
        {
            List<Apparel> candidates = FindAllApparel(
                target,
                slot,
                worker,
                mapApparel,
                AllApparelLayers,
                policy);

            if (WardrobeModSettingsExtensions.DebugLoggingEnabled)
            {
                Log.Message(
                    $"[Wardrobe] Full outfit scan: " +
                    $"target={target.LabelShortCap}, " +
                    $"candidates={candidates.Count}\n" +
                    $"  slot: {DescribeSlotSettings(slot)}");
            }

            if (candidates.Count == 0)
            {
                return null;
            }

            Apparel best = null;
            int count = candidates.Count;

            for (int i = 0; i < count; i++)
            {
                Apparel candidate = candidates[i];

                if (!CanUseFullOutfitCandidate(
                    target,
                    slot,
                    candidate,
                    wornApparel,
                    protectedExactDefs,
                    availableExactDefs,
                    env))
                {
                    continue;
                }

                if (WardrobeModSettingsExtensions.DebugLoggingEnabled)
                {
                    Log.Message(
                        $"[Wardrobe] Candidate OK: {candidate.def.defName}, " +
                        $"score={DescribeScore(candidate, slot, env)}, " +
                        $"maintenance={GetMaintenanceMode(slot, env)}");
                }

                if (best == null ||
                    CompareApparel(candidate, best, slot, env) > 0)
                {
                    best = candidate;
                }
            }

            return best != null
                ? JobMaker.MakeJob(JobDefOf.ForceTargetWear, target, best)
                : null;
        }

        private static Job MakeSelfWearJob(Job wearJob)
        {
            Pawn target = wearJob.targetA.Thing as Pawn;
            Apparel apparel = wearJob.targetB.Thing as Apparel;

            if (target == null || apparel == null)
            {
                return wearJob;
            }

            return JobMaker.MakeJob(
                WardrobeJobDefOf.WardrobeAttendant_SelfWearApparel,
                target,
                apparel);
        }

        private static bool CanUseFullOutfitCandidate(
            Pawn target,
            WardrobeSlot slot,
            Apparel candidate,
            List<Apparel> wornApparel,
            HashSet<ThingDef> protectedExactDefs,
            List<ThingDef> availableExactDefs,
            WardrobeEnvironmentContext env = null)
        {
            if (target?.RaceProps?.body == null ||
                slot == null ||
                candidate == null ||
                candidate.Destroyed ||
                candidate.def?.apparel == null)
            {
                LogFullOutfitRejection(
                    target,
                    candidate,
                    slot,
                    "basic availability or wearability");
                return false;
            }

            if (wornApparel == null)
            {
                LogFullOutfitRejection(
                    target,
                    candidate,
                    slot,
                    "worn apparel list is null");
                return false;
            }

            if (wornApparel.Contains(candidate))
            {
                LogFullOutfitRejection(
                    target,
                    candidate,
                    slot,
                    "candidate is already worn");
                return false;
            }

            if (protectedExactDefs != null &&
                protectedExactDefs.Contains(candidate.def))
            {
                LogFullOutfitRejection(
                    target,
                    candidate,
                    slot,
                    "candidate def is protected by an exact item rule");
                return false;
            }

            if (env != null &&
                !PassesAutoEnvironmentCandidateFilter(
                    target,
                    slot,
                    candidate,
                    wornApparel,
                    env))
            {
                LogFullOutfitRejection(
                    target,
                    candidate,
                    slot,
                    "does not satisfy the active environment maintenance requirement");

                return false;
            }

            int wornCount = wornApparel.Count;

            for (int i = 0; i < wornCount; i++)
            {
                Apparel worn = wornApparel[i];

                if (worn == null ||
                    worn.Destroyed ||
                    worn.def == null)
                {
                    continue;
                }

                if (ApparelUtility.CanWearTogether(
                        candidate.def,
                        worn.def,
                        target.RaceProps.body))
                {
                    continue;
                }

                if (protectedExactDefs != null &&
                    protectedExactDefs.Contains(worn.def))
                {
                    LogFullOutfitRejection(
                        target,
                        candidate,
                        slot,
                        $"conflicts with protected exact apparel {worn.def.defName}");
                    return false;
                }

                bool wornFailsQualityFilter =
                    !slot.MatchesApparelIgnoreDurability(worn);

                if (wornFailsQualityFilter)
                {
                    continue;
                }

                if (IsApparelLocked(target, worn) &&
                    !slot.allowWorkerRemoveLocked)
                {
                    LogFullOutfitRejection(
                        target,
                        candidate,
                        slot,
                        $"would require removing locked apparel {worn.def.defName}");

                    return false;
                }

                if (!ShouldReplaceFullOutfitWornApparel(
                    slot,
                    candidate,
                    worn,
                    env))
                {
                    LogFullOutfitRejection(
                        target,
                        candidate,
                        slot,
                        $"conflicts with worn {worn.def.defName}, " +
                        $"candidateScore={GetScore(candidate, slot, env)}, " +
                        $"wornScore={GetScore(worn, slot, env)}, " +
                        $"candidateCondition={GetCondition(candidate)}, " +
                        $"wornCondition={GetCondition(worn)}, " +
                        $"threshold={(slot.useDurabilityThreshold ? slot.durabilityThreshold.ToString("0.##") : "disabled")}, " +
                        $"allowEarlyReplacement={slot.allowEarlyReplacement}");

                    return false;
                }
            }

            if (availableExactDefs != null)
            {
                int exactCount = availableExactDefs.Count;

                for (int i = 0; i < exactCount; i++)
                {
                    ThingDef exactDef = availableExactDefs[i];

                    if (exactDef == null ||
                        candidate.def == exactDef ||
                        ApparelUtility.CanWearTogether(
                            candidate.def,
                            exactDef,
                            target.RaceProps.body))
                    {
                        continue;
                    }

                    LogFullOutfitRejection(
                        target,
                        candidate,
                        slot,
                        $"conflicts with available exact apparel {exactDef.defName}");
                    return false;
                }
            }

            return true;
        }

        private static void LogFullOutfitRejection(
            Pawn target,
            Apparel candidate,
            WardrobeSlot slot,
            string reason)
        {
            if (!WardrobeModSettingsExtensions.DebugLoggingEnabled)
            {
                return;
            }

            Log.Message(
                $"[Wardrobe] Full outfit candidate rejected for " +
                $"{target?.LabelShortCap ?? "null"}: " +
                $"{candidate?.def?.defName ?? "null"}, " +
                $"slot={slot?.slotName ?? "null"}, " +
                $"reason={reason}");
        }

        private static bool CanUseFullOutfitReplacementCandidate(
            Pawn target,
            WardrobeSlot slot,
            Apparel candidate,
            Apparel worn,
            List<Apparel> wornApparel,
            HashSet<ThingDef> protectedExactDefs,
            List<ThingDef> availableExactDefs,
            WardrobeEnvironmentContext env)
        {
            if (target?.RaceProps?.body == null ||
                slot == null ||
                candidate == null ||
                candidate.Destroyed ||
                candidate.def?.apparel == null ||
                wornApparel.Contains(candidate) ||
                protectedExactDefs.Contains(candidate.def))
            {
                return false;
            }

            if (env != null &&
                !PassesAutoEnvironmentCandidateFilter(
                    target,
                    slot,
                    candidate,
                    wornApparel,
                    env))
            {
                return false;
            }

            int wornCount = wornApparel.Count;

            for (int i = 0; i < wornCount; i++)
            {
                Apparel otherWorn = wornApparel[i];

                if (otherWorn == null ||
                    otherWorn.Destroyed ||
                    otherWorn.def == null)
                {
                    continue;
                }

                if (ApparelUtility.CanWearTogether(
                        candidate.def,
                        otherWorn.def,
                        target.RaceProps.body))
                {
                    continue;
                }

                if (protectedExactDefs.Contains(otherWorn.def))
                {
                    return false;
                }

                bool otherWornFailsQualityFilter =
                    !slot.MatchesApparelIgnoreDurability(otherWorn);

                if (otherWornFailsQualityFilter)
                {
                    continue;
                }

                if (IsApparelLocked(target, otherWorn) &&
                    !slot.allowWorkerRemoveLocked)
                {
                    LogFullOutfitRejection(
                        target,
                        candidate,
                        slot,
                        "would require removing locked apparel");

                    return false;
                }

                if (!ShouldReplaceFullOutfitWornApparel(
                        slot,
                        candidate,
                        otherWorn,
                        env))
                {
                    LogFullOutfitRejection(
                        target,
                        candidate,
                        slot,
                        "does not improve the worn apparel enough");

                    return false;
                }
            }

            int exactCount = availableExactDefs.Count;

            for (int i = 0; i < exactCount; i++)
            {
                ThingDef exactDef = availableExactDefs[i];

                if (candidate.def != exactDef &&
                    !ApparelUtility.CanWearTogether(
                        candidate.def,
                        exactDef,
                        target.RaceProps.body))
                {
                    return false;
                }
            }

            return true;
        }

        private static bool ShouldReplaceFullOutfitWornApparel(
            WardrobeSlot slot,
            Apparel candidate,
            Apparel worn,
            WardrobeEnvironmentContext env = null)
        {
            if (slot.onlyCorpseApparel &&
                candidate.WornByCorpse &&
                !worn.WornByCorpse)
            {
                return true;
            }

            float candidateScore = GetScore(candidate, slot, env);
            float wornScore = GetScore(worn, slot, env);

            if (!slot.useDurabilityThreshold)
            {
                return candidateScore >= wornScore + EarlyReplacementScoreMargin;
            }

            if (GetCondition(worn) < slot.durabilityThreshold)
            {
                return GetCondition(candidate) >= slot.durabilityThreshold;
            }

            if (!slot.allowEarlyReplacement)
            {
                return false;
            }

            return GetCondition(candidate) >= slot.durabilityThreshold &&
                   candidateScore >= wornScore + EarlyReplacementScoreMargin;
        }

        // Availability of exact defs intentionally uses the cached full-map
        // candidate scan (not a phased/stored-only scan): it feeds the
        // full-outfit protection logic, which must keep seeing every
        // reachable exact candidate.
        private static List<ThingDef> GetAvailableExactDefs(
            Pawn target,
            Pawn worker,
            List<Thing> mapApparel,
            List<WardrobeSlot> slots,
            ApparelPolicy policy,
            WardrobeEnvironmentContext env = null)
        {
            var result = AvailableExactDefsScratch;
            result.Clear();

            int count = slots.Count;

            if (target?.apparel == null)
            {
                return result;
            }

            List<Apparel> wornApparel = target.apparel.WornApparel;
            HashSet<ThingDef> protectedExactDefs = GetProtectedExactDefs(target);

            for (int i = 0; i < count; i++)
            {
                WardrobeSlot slot = slots[i];

                if (slot == null ||
                    !slot.enabled ||
                    slot.mode != WardrobeSlotMode.ExactItem ||
                    slot.exactApparelDef?.apparel == null ||
                    !IsExactSlotWearable(target, slot) ||
                    result.Contains(slot.exactApparelDef))
                {
                    continue;
                }

                Apparel candidate = GetCachedExactCandidate(
                    target,
                    slot,
                    worker,
                    mapApparel,
                    wornApparel,
                    policy,
                    protectedExactDefs,
                    slots,
                    i,
                    env);

                if (candidate != null)
                {
                    result.Add(slot.exactApparelDef);
                }
            }

            return result;
        }

        private static List<Thing> GetMapApparel(Map map)
        {
            if (map == null)
            {
                return EmptyThingList;
            }

            int currentTick = Find.TickManager?.TicksGame ?? 0;

            if (!ApparelCaches.TryGetValue(map, out var cache) ||
                cache == null ||
                cache.Tick != currentTick ||
                cache.Apparel == null)
            {
                cache ??= new WardrobeApparelCache();
                cache.Tick = currentTick;
                cache.Apparel = map.listerThings.ThingsInGroup(
                    ThingRequestGroup.Apparel);

                ApparelCaches[map] = cache;
            }

            return cache.Apparel;
        }

        private static readonly List<Apparel> ScratchApparelCandidates =
            new List<Apparel>();

        private static readonly List<Thing> EmptyThingList =
            new List<Thing>();

        private static List<Apparel> FindAllApparel(
            Pawn target,
            WardrobeSlot slot,
            Pawn worker,
            List<Thing> mapApparel,
            List<ApparelLayerDef> layers,
            ApparelPolicy policy)
        {
            ScratchApparelCandidates.Clear();

            List<Apparel> result = ScratchApparelCandidates;

            if (target == null || worker == null || slot == null || mapApparel == null)
            {
                return result;
            }

            int count = mapApparel.Count;

            for (int i = 0; i < count; i++)
            {
                if (mapApparel[i] is not Apparel apparel ||
                    apparel.Destroyed ||
                    apparel.def?.apparel?.layers == null)
                {
                    continue;
                }

                if (slot.mode == WardrobeSlotMode.ExactItem &&
                    apparel.def != slot.exactApparelDef)
                {
                    continue;
                }

                if (!slot.AllowsCorpseApparel(apparel) ||
                    !MatchesAnyLayer(apparel.def.apparel.layers, layers) ||
                    !slot.AllowsApparel(apparel) ||
                    (policy != null && !policy.filter.Allows(apparel)) ||
                    apparel.IsForbidden(worker) ||
                    apparel.IsBurning() ||
                    !CanTargetWear(apparel, target))
                {
                    continue;
                }

                if (!worker.CanReserveAndReach(
                    apparel, PathEndMode.ClosestTouch, Danger.Deadly))
                {
                    if (WardrobeModSettingsExtensions.DebugLoggingEnabled)
                    {
                        Log.Message(
                            $"[Wardrobe] Apparel rejected: " +
                            $"worker={worker.LabelShortCap}, " +
                            $"apparel={apparel.def.defName}, " +
                            $"reason=worker cannot reserve or reach apparel");
                    }

                    continue;
                }

                result.Add(apparel);
            }

            return result;
        }

        private static Apparel FindBestApparel(
            Pawn target,
            WardrobeSlot slot,
            Pawn worker,
            List<Thing> mapApparel,
            List<ApparelLayerDef> layers,
            ApparelPolicy policy,
            WardrobeEnvironmentContext env = null)
        {
            if (target == null || worker == null || slot == null || mapApparel == null)
            {
                return null;
            }

            ThingDef requiredDef = slot.mode == WardrobeSlotMode.ExactItem
                ? slot.exactApparelDef
                : null;

            if (slot.mode == WardrobeSlotMode.ExactItem && requiredDef?.apparel == null)
            {
                return null;
            }

            Apparel best = null;
            float bestScore = float.MinValue;
            int count = mapApparel.Count;

            for (int i = 0; i < count; i++)
            {
                if (mapApparel[i] is not Apparel apparel ||
                    apparel.Destroyed ||
                    apparel.def?.apparel == null ||
                    (requiredDef != null && apparel.def != requiredDef))
                {
                    continue;
                }

                var apparelLayers = apparel.def.apparel.layers;

                if (!slot.AllowsCorpseApparel(apparel) ||
                    apparelLayers == null ||
                    !MatchesAnyLayer(apparelLayers, layers) ||
                    !slot.AllowsApparel(apparel) ||
                    (policy != null && !policy.filter.Allows(apparel)) ||
                    apparel.IsForbidden(worker) ||
                    apparel.IsBurning() ||
                    !CanTargetWear(apparel, target))
                {
                    continue;
                }

                if (!worker.CanReserveAndReach(
                        apparel, PathEndMode.ClosestTouch, Danger.Deadly))
                {
                    continue;
                }

                float score = GetScore(apparel, slot, env);

                if (score > bestScore)
                {
                    best = apparel;
                    bestScore = score;
                }
            }

            return best;
        }

        private static bool NeedsExactReplacement(
            WardrobeSlot slot,
            List<Apparel> wornApparel,
            Apparel candidate,
            WardrobeEnvironmentContext env = null)
        {
            Apparel currentBest = null;
            bool hasCorpseWornItem = false;

            int wornCount = wornApparel?.Count ?? 0;

            for (int i = 0; i < wornCount; i++)
            {
                var apparel = wornApparel[i];

                if (apparel == null ||
                    apparel.Destroyed ||
                    apparel.def != slot.exactApparelDef ||
                    !slot.MatchesApparelIgnoreDurability(apparel))
                {
                    continue;
                }

                if (apparel.WornByCorpse)
                {
                    hasCorpseWornItem = true;
                }

                if (currentBest == null ||
                    GetScore(apparel, slot, env) > GetScore(currentBest, slot, env))
                {
                    currentBest = apparel;
                }
            }

            if (currentBest == null)
            {
                return true;
            }

            if (slot.onlyCorpseApparel && !hasCorpseWornItem)
            {
                return true;
            }

            float candidateScore = GetScore(candidate, slot, env);
            float currentScore = GetScore(currentBest, slot, env);

            if (!slot.useDurabilityThreshold)
            {
                return candidateScore >= currentScore + EarlyReplacementScoreMargin;
            }

            if (GetCondition(currentBest) < slot.durabilityThreshold)
            {
                return GetCondition(candidate) >= slot.durabilityThreshold;
            }

            if (!slot.allowEarlyReplacement)
            {
                return false;
            }

            return GetCondition(candidate) >= slot.durabilityThreshold &&
                   candidateScore >= currentScore + EarlyReplacementScoreMargin;
        }

        private static HashSet<ThingDef> GetProtectedExactDefs(Pawn target)
        {
            var result = ProtectedExactDefsScratch;
            result.Clear();

            var component = WardrobeGameComponent.Get;

            if (target == null ||
                component == null ||
                !component.TryGetSlots(target, out var slots))
            {
                return result;
            }

            for (int i = 0; i < slots.Count; i++)
            {
                var slot = slots[i];

                if (slot == null ||
                    !slot.enabled ||
                    slot.mode != WardrobeSlotMode.ExactItem ||
                    slot.exactApparelDef == null ||
                    !IsExactSlotWearable(target, slot))
                {
                    continue;
                }

                result.Add(slot.exactApparelDef);
            }

            return result;
        }

        private static bool IsRemovalCandidate(
            Apparel apparel,
            WardrobeSlot slot)
        {
            if (apparel == null || slot == null)
            {
                return false;
            }

            if (slot.mode == WardrobeSlotMode.ExactItem &&
                apparel.def != slot.exactApparelDef)
            {
                return false;
            }

            if (slot.onlyCorpseApparel && !apparel.WornByCorpse)
            {
                return true;
            }

            bool failsQualityFilter = !slot.MatchesApparelIgnoreDurability(apparel);

            bool belowDurabilityThreshold =
                slot.useDurabilityThreshold &&
                GetCondition(apparel) < slot.durabilityThreshold;

            return failsQualityFilter || belowDurabilityThreshold;
        }

        private static bool MatchesSlot(Apparel apparel, WardrobeSlot slot)
        {
            return slot.mode == WardrobeSlotMode.ExactItem
                ? apparel.def == slot.exactApparelDef
                : slot.MatchesApparelIgnoreDurability(apparel);
        }

        private static bool IsBetterThan(
            Apparel candidate,
            Apparel current,
            WardrobeSlot slot)
        {
            return CompareApparel(candidate, current, slot) > 0;
        }

        private static int CompareApparel(
            Apparel a,
            Apparel b,
            WardrobeSlot slot,
            WardrobeEnvironmentContext env = null)
        {
            float scoreA = GetScore(a, slot, env);
            float scoreB = GetScore(b, slot, env);

            int byScore = scoreA.CompareTo(scoreB);

            if (byScore != 0)
            {
                return byScore;
            }

            int byHitPoints = a.HitPoints.CompareTo(b.HitPoints);

            if (byHitPoints != 0)
            {
                return byHitPoints;
            }

            return a.thingIDNumber.CompareTo(b.thingIDNumber);
        }

        private static float GetScore(
            Apparel apparel,
            WardrobeSlot slot,
            WardrobeEnvironmentContext env = null)
        {
            if (apparel == null)
            {
                return float.MinValue;
            }

            if (slot == null || !slot.HasProtectionPriorities)
            {
                return GetDefaultScore(apparel);
            }

            int currentTick = Find.TickManager?.TicksGame ?? 0;

            if (ApparelScoreCacheTick != currentTick)
            {
                ApparelScoreCache.Clear();
                ApparelScoreCacheTick = currentTick;
            }

            int envSignature = env?.Signature ?? 0;
            var cacheKey = (apparel.thingIDNumber, slot, envSignature);

            if (ApparelScoreCache.TryGetValue(cacheKey, out float cachedScore))
            {
                return cachedScore;
            }

            float score = GetCondition(apparel) * 10f;

            if (slot.prioritizeArmor)
            {
                score += apparel.GetStatValue(StatDefOf.ArmorRating_Sharp) * 100f;
            }

            if (slot.prioritizeArmorBlunt)
            {
                score += apparel.GetStatValue(StatDefOf.ArmorRating_Blunt) * 100f;
            }

            if (slot.prioritizeArmorHeat)
            {
                score += apparel.GetStatValue(StatDefOf.ArmorRating_Heat) * 100f;
            }

            if (slot.autoEnvironment && env != null)
            {
                float coldWeight = 10f;
                float heatWeight = 10f;

                if (env.ColdHazard)
                {
                    coldWeight += 500f;
                }

                if (env.ColdEffect)
                {
                    coldWeight += 200f;
                }

                if (env.HeatHazard)
                {
                    heatWeight += 500f;
                }

                if (env.HeatEffect)
                {
                    heatWeight += 200f;
                }

                score += Mathf.Clamp01(
                    GetColdInsulationBenefit(apparel) / 100f) * coldWeight;

                score += Mathf.Clamp01(
                    apparel.GetStatValue(StatDefOf.Insulation_Heat) / 100f) * heatWeight;

                float toxWeight = 10f;

                if (env.ToxicityHazard)
                {
                    toxWeight += 800f;
                }

                if (env.ToxicityEffect)
                {
                    toxWeight += 200f;
                }

                float toxOffset = GetEquippedStatOffset(
                    apparel,
                    StatDefOf.ToxicEnvironmentResistance);

                score += Mathf.Clamp01(toxOffset) * toxWeight;

                float vacWeight = 10f;

                if (env.VacuumHazard)
                {
                    vacWeight += 1000f;
                }

                if (env.VacuumEffect)
                {
                    vacWeight += 500f;
                }

                float vacOffset = GetEquippedStatOffset(
                    apparel,
                    StatDefOf.VacuumResistance);

                score += Mathf.Clamp01(vacOffset) * vacWeight;
            }
            else
            {
                if (slot.prioritizeCold)
                {
                    score += Mathf.Clamp01(
                        GetColdInsulationBenefit(apparel) / 100f) * 100f;
                }

                if (slot.prioritizeHeat)
                {
                    score += Mathf.Clamp01(
                        apparel.GetStatValue(StatDefOf.Insulation_Heat) / 100f) * 100f;
                }

                if (slot.prioritizeToxicity)
                {
                    float toxicityOffset = GetEquippedStatOffset(
                        apparel,
                        StatDefOf.ToxicEnvironmentResistance);

                    score += Mathf.Clamp01(toxicityOffset) * 400f;
                }

                if (slot.prioritizeVacuum)
                {
                    float vacuumOffset = GetEquippedStatOffset(
                        apparel,
                        StatDefOf.VacuumResistance);

                    score += Mathf.Clamp01(vacuumOffset) * 500f;
                }
            }

            ApparelScoreCache[cacheKey] = score;
            return score;
        }

        private static float GetColdInsulationBenefit(Apparel apparel)
        {
            if (apparel == null)
            {
                return 0f;
            }

            return Mathf.Abs(apparel.GetStatValue(StatDefOf.Insulation_Cold));
        }

        private static float GetEquippedStatOffset(
            Apparel apparel,
            StatDef statDef)
        {
            if (apparel?.def?.equippedStatOffsets == null ||
                statDef == null)
            {
                return 0f;
            }

            List<StatModifier> offsets = apparel.def.equippedStatOffsets;
            int count = offsets.Count;

            for (int i = 0; i < count; i++)
            {
                StatModifier offset = offsets[i];

                if (offset?.stat == statDef)
                {
                    return offset.value;
                }
            }

            return 0f;
        }

        private static float GetDefaultScore(Apparel apparel)
        {
            if (apparel == null)
            {
                return float.MinValue;
            }

            return GetQualityScore(apparel) +
                   GetCondition(apparel) * 10f +
                   apparel.GetStatValue(StatDefOf.ArmorRating_Sharp) * 100f;
        }

        private static float GetQualityScore(Apparel apparel)
        {
            var quality = apparel?.TryGetComp<CompQuality>()?.Quality;

            return quality == null ? 0f : (int)quality.Value;
        }

        private static float GetProtectionStat(Apparel apparel, string statDefName)
        {
            ResolveProtectionStats();

            StatDef statDef = statDefName switch
            {
                "Insulation_Cold" => InsulationColdStat,
                "Insulation_Heat" => InsulationHeatStat,
                "ToxicEnvironmentResistance" => ToxicityStat,
                "VacuumResistance" => VacuumStat,
                _ => null
            };

            if (statDef == null)
            {
                return 0f;
            }

            return apparel.GetStatValue(statDef);
        }

        private static void ResolveProtectionStats()
        {
            if (ProtectionStatsResolved)
            {
                return;
            }

            InsulationColdStat = DefDatabase<StatDef>.GetNamedSilentFail(
                "Insulation_Cold");

            InsulationHeatStat = DefDatabase<StatDef>.GetNamedSilentFail(
                "Insulation_Heat");

            ToxicityStat = DefDatabase<StatDef>.GetNamedSilentFail(
                "ToxicEnvironmentResistance");

            VacuumStat = DefDatabase<StatDef>.GetNamedSilentFail(
                "VacuumResistance");

            ProtectionStatsResolved = true;
        }

        private static readonly Dictionary<(int, WardrobeSlot, int), float> ApparelScoreCache =
            new Dictionary<(int, WardrobeSlot, int), float>();

        private static int ApparelScoreCacheTick = -1;

        private static StatDef InsulationColdStat;
        private static StatDef InsulationHeatStat;
        private static StatDef ToxicityStat;
        private static StatDef VacuumStat;
        private static bool ProtectionStatsResolved;

        private static float GetCondition(Apparel apparel)
        {
            return apparel.HitPoints / (float)Math.Max(1, apparel.MaxHitPoints);
        }

        private static bool CanTargetWear(Apparel apparel, Pawn target)
        {
            return apparel != null &&
                   target != null &&
                   ApparelUtility.HasPartsToWear(target, apparel.def) &&
                   apparel.def.apparel != null &&
                   apparel.def.apparel.PawnCanWear(target);
        }

        private static bool MatchesAnyLayer(
            List<ApparelLayerDef> apparelLayers,
            List<ApparelLayerDef> requiredLayers)
        {
            if (apparelLayers == null)
            {
                return false;
            }

            if (requiredLayers == null || requiredLayers.Count == 0)
            {
                return true;
            }

            for (int i = 0; i < requiredLayers.Count; i++)
            {
                if (apparelLayers.Contains(requiredLayers[i]))
                {
                    return true;
                }
            }

            return false;
        }

        private static void LogRemoveJob(Pawn target, WardrobeSlot slot, Job job)
        {
            if (!WardrobeModSettingsExtensions.DebugLoggingEnabled)
            {
                return;
            }

            var apparel = job.targetB.Thing as Apparel;

            Log.Message(
                $"[Wardrobe] Remove job created for {target.LabelShortCap}: " +
                $"slot={slot.slotName}, " +
                $"apparel={(apparel != null ? apparel.def.defName : "none")}, " +
                $"additional={(job.targetQueueB?.Count ?? 0)}");
        }

        private static void LogWearJob(Pawn target, WardrobeSlot slot, Job job)
        {
            if (!WardrobeModSettingsExtensions.DebugLoggingEnabled)
            {
                return;
            }

            Apparel candidate = job.targetB.Thing as Apparel;
            WardrobeEnvironmentContext env = GetEnvironmentContext(target);

            var sb = new System.Text.StringBuilder();

            sb.Append(
                $"[Wardrobe] Job created for {target.LabelShortCap}: " +
                $"slot={slot.slotName}, mode={slot.mode}, " +
                $"apparel={(candidate != null ? candidate.def.defName : "none")}");

            sb.Append("\n  slot: ").Append(DescribeSlotSettings(slot));

            if (candidate != null)
            {
                List<Apparel> worn = target.apparel?.WornApparel;

                sb.Append("\n  selected score: ")
                    .Append(DescribeScore(candidate, slot, env));

                sb.Append("\n  maintenance: mode=")
                    .Append(GetMaintenanceMode(slot, env))
                    .Append(", passes=")
                    .Append(YesNo(PassesAutoEnvironmentCandidateFilter(
                        target, slot, candidate, worn, env)));

                bool anyReplaced = false;

                if (worn != null && target.RaceProps?.body != null)
                {
                    for (int i = 0; i < worn.Count; i++)
                    {
                        Apparel other = worn[i];

                        if (other == null ||
                            other.Destroyed ||
                            other.def == null ||
                            ApparelUtility.CanWearTogether(
                                candidate.def,
                                other.def,
                                target.RaceProps.body))
                        {
                            continue;
                        }

                        anyReplaced = true;

                        sb.Append("\n  replaces: ")
                            .Append(other.def.defName)
                            .Append(" score=")
                            .Append(DescribeScore(other, slot, env))
                            .Append(", condition=")
                            .Append(GetCondition(other).ToString("0.##"))
                            .Append(", locked=")
                            .Append(YesNo(IsApparelLocked(target, other)));
                    }
                }

                if (!anyReplaced)
                {
                    sb.Append("\n  replaces: none (free slot)");
                }
            }

            Log.Message(sb.ToString());
        }

        private static void LogDebug(string message)
        {
            if (WardrobeModSettingsExtensions.DebugLoggingEnabled)
            {
                Log.Message($"[Wardrobe] {message}");
            }
        }
    }
}