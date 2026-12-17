using System;
using System.Collections.Generic;
using System.Linq;
using TMPro;
using UnityEngine;
using UnityEngine.UI;
using static OniResourceBalance.GameText;

namespace OniResourceBalance;

internal sealed partial class ResourcePlanningPanel
{
    private RectTransform guideView;
    private TextMeshProUGUI guideColony, guideSituation;

    private void BuildGuide(RectTransform parent)
    {
        guideView = Rect("GuideView", parent, Vector2.zero, Vector2.one);
        var content = MakeScrollArea(guideView, "GuideTopics", Vector2.zero, Vector2.one);
        ((RectTransform)content.parent.parent).offsetMin = new Vector2(0, ToolbarHeight + 1);
        guideColony = FitText(Label(content, "", BodyTextSize, color: HeaderColor), MinimumTextSize);
        guideColony.margin = new Vector4(8, 4, 8, 4);
        guideColony.gameObject.AddComponent<LayoutElement>().minHeight = ButtonHeight + 5;

        guideSituation = AddMessage(content, "", TextColor);
        AddGuideSection(content, Tr("从现场查起", "Inspect the colony"),
            Tr("点「收支 → 查区域」，框住床铺、工作区或农田。只统计已探索格。气体种类和气压要一起看。可在同一个框内继续查作物或设备。\n" +
                "点「查产耗链」逐项切换用料和产物。管路可达表示存在有向路径，不能保证有流量。缺电先看电路，待料查运输，出口受阻查下游。\n" +
                "展开食物总热量看口粮。进食许可会限制可分配库存。预计能收获时，另查采收、烹饪和搬运。",
                "Flow → Area reads visible tiles. Check both gas type and pressure. Inspect crops or machines in the same area. Trace inputs and outputs. A path does not prove delivery. Check power, hauling and outlets. Food coverage uses dietary permissions. Check harvest, cooking and hauling separately."),expanded:true);
        AddGuideSection(content, Tr("读收支表", "Reading the balance"),
            Tr("先看「诊断 → 概况」中的持续净消耗和补给间隔。环境看已探索格子，电力看电池，其他物资看可用库存。点一行可查来源和设备位置。\n" +
                "改造前点「记下此刻」。小窗库存差值会自动更新，点「结束对比」清除标记。\n" +
                "「比产耗」按当前配置估算每周期产耗，并与完整记录比较。横线表示没有可比较的数字。满载缺口另算闲置产能的用料。",
                "Open Diagnose → Overview to check net losses and delivery intervals. Check explored tiles, battery charge or available inventory. Select a row for sources and locations.\n" +
                "Mark before a change. The HUD updates stock differences automatically. Choose End mark to finish. Flows compares the plan to complete records. A dash means no comparable value."));
        AddGuideSection(content, Tr("诊断和设备实测", "Diagnostics and trials"),
            Tr("缺氧时进「供氧与用电」，点设备定位。卫生间回水看「卫生间用水」。想扩建就进「生产计划」换资源、调需求，查看要补什么。环境取用比例只影响这次试算。\n" +
                "「游戏日报」按游戏夜间结算汇总所有星球。右边是当前星球所选日期的食物去向，按整周期统计。\n" +
                "进「设备实测」勾选或框选设备，记录完成后点「保存用于对比」。改动后按原时长复测。整周期模式等到下一周期开始。",
                "Check oxygen and water, locate a device, or model extra demand in Supply plan. Daily report spans the colony. Local food flows follow the selected day and cover a full cycle. Trials compare a baseline A to a run B after one change."));
        AddGuideSection(content, Tr($"近 {CycleMeasurements.AverageCycles} 周期均值", $"{CycleMeasurements.AverageCycles}-cycle means"),
            Tr($"在最近 {CycleMeasurements.AverageCycles} 个已结束周期内，对完整观测的周期总量取算术平均。净额使用产耗都完整的周期。在资源的「收支明细」里展开逐周期总量。周期总量随存档保存，3 秒明细留在当前会话。",
                $"Within the last {CycleMeasurements.AverageCycles} completed cycles, cycles with full coverage contribute equally. Mean net uses cycles with complete paired output and input. Expand daily records under Measurements. Daily totals travel with the save. Three-second detail stays in the current session."));
        AddGuideSection(content, Tr("资源单位和实际用料", "Material units and actual debits"),
            Tr("游戏元素按 kg，食品按热量，其余按游戏定义用份或 kg。净水器等转换器按库存实际扣料的材料记账。来源明细可对照游戏原生累计值、库存实扣量和两者的差值。",
                "Elements use kg, food uses calories, and other materials use units or kg according to the game. Converters record the actual material removed from storage. Source details compare native counters with the recorded debits."));
        AddGuideSection(content, Tr("流向图", "Flow network"),
            Tr("从概况进入只显示当前资源和直接上下游，点「全图」展开。实线有正向结算或历史速率，虚线未见正向产耗。箭头表示加工关系，不能证明两台设备之间已经送达。",
                "Overview opens direct neighbors. All expands the graph. Solid links have positive activity or historical rates. Dashed links have none. Recipe arrows cannot establish delivery."));
        AddGuideSection(content, Tr("复制人每周期需求", "Duplicant requirements"),
            Tr("1 周期 = 600 游戏秒。默认难度下，无修正的普通复制人每周期需要约 1,000 kcal 和 60 kg 可呼吸气体。\n" +
                "口粮和耗气按个体难度、特质和效果修正。实测按游戏实际吸入的气体分开累计，服装和仿生氧气罐按吸入时结算。换版前未计呼吸的旧周期不参与对应耗气均值。",
                "One cycle is 600 game seconds. A regular duplicant on default difficulty needs about 1,000 kcal and 60 kg of breathable gas per cycle before modifiers.\n" +
                "The balance uses each duplicant's live modifiers. Actual breathing is recorded by gas when consumed, including suit and bionic tanks. Older cycles without breathing are omitted from those gas-use averages."));
        AddGuideSection(content, Tr("库存、缺口和缓冲", "Stock, deficits and buffers"),
            Tr("可撑周期 = 可用库存 ÷ 每周期理论净缺口。库存取本星球可调拨物资。地格和管网的存量可结合元素覆盖和管道状态另行核对。\n" +
                "停供期间的缓冲量 ≈ 净消耗速率 × 停供秒数。例如停供 120 秒、缺口 2 kg/s，需要约 240 kg 的可用缓冲。",
                "Cycles of cover = available stock ÷ estimated net deficit per cycle. Stock uses the world's available supplies. Check map tiles and conduits for material held in those systems.\n" +
                "Buffer needed during a supply gap ≈ net demand rate × gap duration. A deficit of 2 kg/s over 120 seconds needs about 240 kg of usable buffer."));
        AddGuideSection(content, Tr("电解与用水", "Electrolysis and water"),
            Tr("满载电解器每秒用 1 kg 水，产生 0.888 kg 氧气和 0.112 kg 氢气。目标氧量 ÷ 0.888 = 理想用水量。10 名无修正复制人每周期需氧 600 kg，对应约 676 kg 水，还须给停机和管路留余量。",
                "A full-speed electrolyzer uses 1 kg water per second to make 0.888 kg oxygen and 0.112 kg hydrogen. Divide the oxygen target by 0.888 for ideal water demand. Ten unmodified duplicants need 600 kg oxygen per cycle, or about 676 kg water, with extra capacity for downtime and pipes."));
        AddGuideSection(content, Tr("收获与食物库存", "Harvest and food stock"),
            Tr("热量产率 = 每次收获的可食热量 ÷ 收获间隔。假设每次 600 kcal，生长 3 周期且及时采收，每周期约 200 kcal。若关掉自动采收，成熟后再等 4 周期自然掉果，约为 86 kcal/周期。\n" +
                "采收详情区分距成熟、距自然掉落和重复收获间隔。塔藻先长成分枝，之后按重复的果实成熟计算。实测按产物生成时结算，未采收的周期可为 0。\n" +
                "总热量净额可抵消加工已计入的原料热量。冷藏延缓腐败，常见易腐食物需要深冷（约 −18°C 或更低）与无菌气氛共同停止基准腐败。库存是当下读数。",
                "Calorie yield = edible calories per harvest ÷ time between harvests. At 600 kcal per harvest, three cycles of growth and prompt harvesting yield 200 kcal/cycle. Waiting four extra cycles for a natural drop gives about 86 kcal/cycle.\n" +
                "Timing separates ripening, natural release, and the interval between harvests. Tower Kelp establishes a branch once, then repeats fruit growth. Actuals are recorded when the harvest spawns. A cycle without a harvest can show zero.\n" +
                "Net food energy offsets counted calories used as recipe ingredients. Refrigeration slows spoilage. Common perishables need a deep freeze near −18°C or colder and a sterile atmosphere to stop base spoilage. Stock is a snapshot."));
        AddGuideSection(content, Tr("加工订单与工时", "Current recipe and work time"),
            Tr("每批工时 = 配方时间 × 游戏时间倍率 ÷ 工速。照明、实验室和支援建筑按实际适用条件计入。在制订单用剩余工时。\n" +
                "持续订单向上追溯本星球长期供料，多个订单共用同一份原料预算。有限订单列出短期用量，供料和工时会限制可持续批数。\n" +
                "固定原料的持续订单在资源明细显示供料支持的耗用量和满载用料，产源详情列出每批投入、产物和工时上限。0.5 批相当于两个周期一次，手动填 0 可跳过该配方。",
                "Time per batch = recipe time × game time multiplier ÷ work speed. Lighting, laboratories and support buildings apply where eligible. A started order uses its remaining time.\n" +
                "Infinite orders use the world's sustained supply and share each material budget. Finite orders show short-term amounts. Materials and work time limit the sustained batches.\n" +
                "For a repeating order with fixed inputs, resource details show supported and full-capacity use. Output details show batch inputs, outputs and the work-time limit. 0.5 batches means one batch every two cycles. A manual zero skips a recipe."));
        AddGuideSection(content, Tr("卫生回水与管网", "Bathroom loops and pipes"),
            Tr("普通抽水马桶每次消耗 5 kg 水，排出约 11.7 kg 污染水。洗手池每次 5 kg 进、5 kg 出。净水器回收厕所和洗手的全部回水时，每次如厕的理论净回水为 6.7 kg，且需过滤介质和溢流。过滤后的净水仍可带病菌。\n" +
                "默认液管满包 10 kg、气管 1 kg，约每游戏秒移动一段。理论流量要和泵、处理机、共用管线及出口能力分别比较，回水入管属于输送。",
                "A standard lavatory uses 5 kg of water and releases about 11.7 kg of polluted water. A sink converts 5 kg per use. Sieving all of that return yields a net 6.7 kg per toilet visit, with filter medium and overflow needed. Germs can pass through the sieve.\n" +
                "Default liquid packets hold 10 kg and gas packets 1 kg and move about one segment per game second. Check pumps, processors, shared lines and outlets. Routing return water is a transfer."));
        AddGuideSection(content, Tr("畜舍繁殖与食谱", "Stable breeding and diet"),
            Tr("每周期产蛋 = 周期繁殖进度 ÷ 满槽进度。终生产蛋取成年期产蛋总量的整数部分。驯化个体的正幸福度每点加 225% 基础繁殖速率。痛苦或狭窄可暂停产蛋。供料和幼体产蛋估算列备选。\n" +
                "食物换算 = 产蛋量 × 按蛋种概率加权的每枚热量。打蛋按原生配方，孵化养成按成体可食用掉落。两条路线各自使用同一批蛋。\n" +
                "食谱可应用到同舍同种。未勾选时读取喂食器筛选或唯一食源。有多种可选食物时分别列出。实测记录地面和喂食器的固体食物扣料，以及可啃食植物的生长量消耗。",
                "Eggs per cycle equal cycle progress divided by the full gauge. Floor adult output for lifetime eggs. For tame critters, each positive happiness point adds 225% of the base rate. Miserable or Cramped can pause breeding. Unconfirmed feeding and juvenile forecasts are conditional.\n" +
                "Food equivalent = egg output × calorie yield per egg weighted by egg odds. Cracking uses the native recipe. Raising offspring uses edible adult drops. Both routes use the same eggs.\n" +
                "Copy choices to the same species in a stable. Automatic choices use feeder filters or the only available food. Undetermined food shares are conditional. Actuals include solid food eaten from the floor or a feeder and growth removed from grazed plants."));
        AddGuideSection(content, Tr("树鼠鱼与水生养殖", "Merpips and aquatic ranching"),
            Tr("优先按游戏认定的畜舍归组，水生梳理站可关联同一连通水域。仅有喂鱼器的水池及畜舍内野生个体列为备选。树鼠鱼按原生食谱把鱼子酱和部分蜕壳转为壳灰岩。水下播种没有固定产率。",
                "Game-recognized stables group residents first. Aquatic grooming stations can link a connected pond to its stable. Feeder-only ponds and wild residents are conditional. Merpips convert caviar and certain molts into coquina using their native diet. Aquatic planting has no fixed rate."));
        AddGuideSection(content, Tr("死亡掉落与海苔", "Death drops and Nori"),
            Tr("距自然死亡 = 剩余年龄 ÷ 当前老化速度。换代备选 = 稳定存栏 × 单次掉落 ÷ 自然寿命（周期）。藻蝌蚪完整掉落 10 kg 海苔，正常寿命 5 周期。实测取游戏实际生成的掉落量。",
                "Time to natural death = remaining age ÷ current aging speed. Conditional turnover = stable population × yield per death ÷ natural lifespan in cycles. A Kelpole's full drop is 10 kg of Nori, with a normal lifespan of five cycles. Actuals use the spawned drops."));
        AddGuideSection(content, Tr("热量与蒸汽涡轮", "Heat and steam turbines"),
            Tr("同相升降温的热量变化（kDTU）= 质量（kg）× 比热容（DTU/g·℃）× 温差（℃）。换热还受导热率和接触条件影响。\n" +
                "U60 常规涡轮按蒸汽批次发电。单口稳定供汽 0.4 kg/s 时，每 0.2 秒只进 0.08 kg，低于结算门槛，平均功率上限约 425 W。\n" +
                "以五口吸入 200°C 蒸汽、2 kg/s、95°C 出水为例。蒸汽冷却热流约 2 × 4.179 × 105 = 878 kDTU/s，机体需散热约 4 ＋ 10% × 878 = 92 kDTU/s。",
                "For a single phase, heat change in kDTU = mass in kg × specific heat in DTU/(g·°C) × temperature change in °C. Heat exchange also depends on conductivity and contact.\n" +
                "In U60, steam settles in batches. One inlet at a steady 0.4 kg/s draws 0.08 kg every 0.2 s, below the settlement threshold, so average power is capped near 425 W.\n" +
                "Five inlets at 2 kg/s with 200°C steam and 95°C exhaust remove about 2 × 4.179 × 105 = 878 kDTU/s from the steam. The body needs about 4 + 10% × 878 = 92 kDTU/s of cooling."));
        AddGuideSection(content, Tr("读懂发电和需求", "Reading generation and demand"),
            Tr("涡轮理论值取刷新时的入口工况，堆肥理论值按持续供料与翻堆。" +
                "发电和连续转换质量按游戏结算累计。电力产出是毛发电，消耗包括设备获配电量、发电弃电和电池漏电。\n" +
                "每 3 游戏秒确认计量覆盖，明细可查看 60 秒分段和 3 秒结算的原始量。",
                "Turbine theory uses inlet conditions at refresh. Compost theory assumes continuous feedstock and turning. " +
                "Generation and converter mass are accumulated when the game settles them. Electricity output is gross generation. Input includes delivered power, discarded generation and battery leakage.\n" +
                "Coverage is checked every three game seconds. The breakdown shows raw 60-second bins and three-second settlements."));

        AddGuideSection(content, Tr("电路和蓄电预算", "Circuit and battery budgets"),
            Tr("耗电量（kJ）= 功率（W）× 运行秒数 ÷ 1,000。例如 400 W 运行 75 秒消耗 30 kJ。导线负载按同一时刻的 W 核对，电池缓冲按停发期间的用电量估算。\n" +
                "两台 600 W 设备同时运行 30 秒，周期平均只有 60 W，并发负载为 1,200 W，超过普通导线的 1,000 W 额定值。蓄电量的变化会反映在周期电力净值中。",
                "Energy in kJ = watts × operating seconds ÷ 1,000. A 400 W load running for 75 seconds uses 30 kJ. Check simultaneous watts for wire load and demand during generation gaps for battery capacity.\n" +
                "Two 600 W devices running together for 30 seconds average 60 W over a cycle, while their simultaneous 1,200 W exceeds a standard wire's 1,000 W rating. Changes in stored energy can contribute to the cycle net."));
        AddGuideSection(content, Tr("间歇泉长期产量", "Long-run geyser output"),
            Tr("分析后可查喷发、闲置和休眠计时。无阻塞的长期平均流量 = 喷发流量 × 喷发占比 × 活跃期占比。\n" +
                "缓冲量 ≈ 停供期间的净需求 × 停供时间。例如每周期缺 720 kg，休眠 10 周期，就需约 7.2 吨。入口处理能力按喷发流量规划，用料预算按长期均值规划。\n" +
                "喷口产出估算按喷发期间未过压的时间和流速折算。热气裂缝按游戏生成的气泡和矿物结算，海洋钻机按实扣钻石计量。",
                "Analyze a geyser to see eruption, idle and dormancy timing. Unobstructed long-run rate = eruption rate × eruption duty fraction × active-period fraction.\n" +
                "Buffer ≈ net demand × outage duration. A shortfall of 720 kg per cycle over 10 dormant cycles takes about 7.2 tonnes. Size intake for burst flow and budget supply from the long-run mean.\n" +
                "The separate vent estimate uses the unblocked eruption time and flow rate. Thermal fissures use spawned bubbles and minerals, and Marine Drills use the diamond actually removed from storage."));

        var links = Rect("GuideLinks", guideView, Vector2.zero, Vector2.right);
        links.offsetMax = new Vector2(0, ToolbarHeight);
        ConfigureControls(links);
        MakeButton(links, Tr("中文 Wiki", "ONI Wiki"),
            () => Application.OpenURL("https://oxygennotincluded.wiki.gg/zh/wiki"), 126);
        guideView.gameObject.SetActive(false);
    }

    private void AddGuideSection(RectTransform content, string title, string paragraphs, bool expanded = false)
    {
        var toggle = MakeButton(content, "", null, 0);
        toggle.name = "GuideTopic";
        var body = AddMessage(content, paragraphs, TextColor).gameObject;
        var label = Caption(toggle);
        label.alignment = TextAlignmentOptions.MidlineLeft;
        label.margin = new Vector4(8, 0, 4, 0);
        toggle.onClick += () => SetExpanded(!body.activeSelf);
        SetExpanded(expanded);

        void SetExpanded(bool show)
        {
            body.SetActive(show);
            label.text = (show ? "−  " : "+  ") + title;
            SelectTab(toggle, show);
        }
    }

    private void UpdateGuide()
    {
        guideSituation.text = world == null ? "" :
            world.Meals is { Ready: true, Cover: < 3 } f ? MealSpan(f) + " · " + HarvestNote(f) :
            world.Records.Days.Length < 3 ? Tr("还没有足够历史记录。先从活动区的空气、口粮和取水点查起。", "Limited history. Check air, food and water access.") :
            world.Meals.Ready ? MealSpan(world.Meals) + " · " + HarvestNote(world.Meals) :
            Tr("从任意资源展开，查设备和近期产耗。", "Expand a resource to inspect machines and flows.");
        double food = ColonyDemand(ResourceKey.FoodEnergy);
        double oxygen = ColonyDemand(new ResourceKey("Oxygen", FlowUnit.Kilograms));
        guideColony.text = Tr("本星球复制人每周期 · 口粮 ", "Current colony per cycle · Food ") + Number(food) +
            Tr(" kcal · 氧气 ", " kcal · Oxygen ") + Number(oxygen) + " kg";
        string difficulty = GameRecipes.FoodDifficulty();
        if (difficulty.Length > 0)
            guideColony.text += " · " + difficulty;
    }

    private double ColonyDemand(ResourceKey key)
    {
        if (world == null || !world.Resources.TryGetValue(key, out var row))
            return 0;
        return row.Sources.Where(source => source.Key.PrefabId == MinionConfig.ID ||
            source.Key.PrefabId == BionicMinionConfig.ID).Sum(source => source.Value.Consumed);
    }
}
