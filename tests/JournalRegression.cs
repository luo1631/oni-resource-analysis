using System;
using System.IO;
using System.Linq;
using System.Collections.Generic;
using HarmonyLib;
using UnityEngine;
namespace OniResourceBalance;
[HarmonyPatch(typeof(Game),"Update")]
// Start with a daytime save. Capture both sides of two night and two cycle transitions.
internal static class JournalRegression
{
    static readonly string Dir = Environment.GetEnvironmentVariable("ONI_RESOURCE_TEST_DIRECTORY");
    static int warm, start=-1, checkpoint=0;
    static bool done;
    static void Print(string s) => File.AppendAllText(Path.Combine(Dir,"truth.txt"), s+"\n");
    static Func<MeasurementKey,(ResourceKey Resource, double Scale, bool Output)> map;
    static void Postfix()
    {
        var meter=PlannerSession.Measurements;
        if(done || string.IsNullOrEmpty(Dir) || Environment.GetEnvironmentVariable("ONI_RESOURCE_TEST_PHASE")!="truth" ||
            meter.CurrentWindow==null || ClusterManager.Instance?.activeWorld?.worldInventory?.HasValidCount!=true ||
            ReportManager.Instance?.YesterdaysReport==null || SpeedControlScreen.Instance==null || ++warm<18) return;
        try
        {
            var clock = GameClock.Instance;
            int day = clock.GetCycle();
            var rm=ReportManager.Instance;
            int world=ClusterManager.Instance.activeWorldId;
            if(start<0)
            {
                if (!Path.GetFullPath(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments)).Equals(
                        Path.Combine(Dir, "profile", "Documents"), StringComparison.OrdinalIgnoreCase))
                    throw new Exception("Expected isolated profile.");
                start = day;
                map = GameRecipes.MeasurementMapper();
                var speed=SpeedControlScreen.Instance;
                speed.SetSpeed(2);
                AccessTools.Method(typeof(SpeedControlScreen),"ToggleRidiculousSpeed").Invoke(speed,null);
                for(int i=0;i<8 && speed.IsPaused;i++) speed.TogglePause(false);
                if(speed.IsPaused)throw new Exception("Paused");
            }
            float sec=clock.GetTimeSinceStartOfCycle();
            int stage=2*(day-start)+(rm.TodaysReport.day>day+1 ? 1 : 0);
            if(stage<checkpoint) return;
            if(stage!=checkpoint || meter.CurrentWindow.Cycle!=day)throw new Exception("Clock inconsistency");
            Print($"MARK\t{stage}\t{day+1}\t{sec:R}\t{rm.TodaysReport.day}\t{rm.YesterdaysReport.day}\t{meter.CurrentWindow.ObservedSlots}");
            foreach(var journal in rm.reports.Where(x=>x.day>=start+1).Concat(new[]{rm.TodaysReport}).Distinct())
                foreach(var e in journal.reportEntries)
                    if (e.reportType is ReportManager.ReportType.EnergyCreated or ReportManager.ReportType.EnergyWasted or ReportManager.ReportType.CaloriesCreated or ReportManager.ReportType.OxygenCreated)
                    {
                        Print($"GAME\t{stage}\t{journal.day}\t{e.reportType}\t{e.Positive:R}\t{e.Negative:R}");
                        if(e.reportType==ReportManager.ReportType.CaloriesCreated && journal.day==start+2 && stage==3)
                        {
                            var notes=new List<ReportManager.ReportEntry.Note>();
                            e.CollectNotes(notes);
                            foreach(var n in notes) Print($"FOOD\t{n.note}\t{n.value}");
                        }
                    }
            foreach(var c in meter.RecentCycles.Where(c=>c.Cycle>=start).Concat(new[]{new CycleTotals(meter.CurrentWindow)}))
            {
                foreach(var (k,v) in c.Observations)
                {
                    // The native daily report is cluster-wide. Do not filter by active world.
                    if (v.Estimated || v.Amount <= 0) continue;
                    var (key,scale,output)=map(k);
                    if(key.Unit!=FlowUnit.Kilojoules && key.Unit!=FlowUnit.Kilocalories && key.Id!="Oxygen" && key.Id!="Sand") continue;
                    string name=key.Unit==FlowUnit.Kilocalories?"Calories":key.Unit==FlowUnit.Kilojoules?"Energy":key.Id;
                    Print($"MOD\t{stage}\t{c.Cycle+1}\t{name}\t{(output?1:-1)*v.Amount*scale:R}\t{k.Flow}\t{k.Building}\t{key.Id}\t{v.Slots}\t{k.WorldId}");
                }
            }
            checkpoint++;
            if (stage == 4) {
                var summary=GameRecipes.Read(day,sec,meter);
                var current=summary.Worlds.First(w=>w.Id==world);
                var closed = summary.Journal.Days.First();
                if (closed.Number != rm.YesterdaysReport.day) throw new Exception("Report mismatch");
                Print($"JOURNAL\t{closed.Number}\t{closed.OxygenMade}\t{closed.OxygenUsed}\t{closed.FoodMade}\t{closed.FoodUsed}\t{closed.Generated}\t{closed.Used}\t{closed.Wasted}");
                foreach(var key in current.Resources.Keys){
                    var fact=current.Stocks.Read(key);
                    Print($"STOCK\t{key.Id}\t{fact.Now}\t{fact.Change}\t{fact.PipeChange}\t{fact.Cycles}\t{fact.AvailableChange}");
                }
                Finish(true);
            }
        }
        catch(Exception e){Print(e.ToString());Finish(false);}
    }
    static void Finish(bool pass){done=true;File.WriteAllText(Path.Combine(Dir,"truth.done"),pass?"PASS":"FAIL");Application.Quit(pass?0:3);}
}
