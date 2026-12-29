using CanStudio.Models;
using CanStudio.Services;

var output = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "..", "test-output", "advanced-list-roundtrip.txt"));
Directory.CreateDirectory(Path.GetDirectoryName(output)!);

var expected = new[]
{
    new AdvancedSendItem { Enabled = true, FrameFormat = "标准帧", FrameType = "数据帧", Id = "603", Data = "40 00 61 00 00 00 00 00", Note = "点火状态" },
    new AdvancedSendItem { Enabled = false, FrameFormat = "扩展帧", FrameType = "远程帧", Id = "0CFF2711", Data = "", Note = "查询帧" }
};

await AdvancedListTextService.SaveAsync(output, expected);
var actual = await AdvancedListTextService.LoadAsync(output);

if (actual.Count != expected.Length || actual[0].Id != "603" || actual[0].Data != expected[0].Data || actual[0].Note != "点火状态" || actual[1].FrameFormat != "扩展帧" || actual[1].FrameType != "远程帧" || actual[1].Note != "查询帧")
    throw new InvalidOperationException("高级发送列表 TXT 往返测试失败。");

Console.WriteLine($"PASS: TXT 列表导入导出往返成功，共 {actual.Count} 条。文件：{output}");

// 曲线解析与降采样测试
if (!CurveParserService.TryCompile("0x488", "2-3", "有符号整型", "小端", out var s16LeRule, out var err))
    throw new InvalidOperationException($"s16 LE 编译失败：{err}");
var testFrame = new CanFrame { Id = 0x488, Data = [0x00, 0x01, 0xFE, 0xFF, 0x00, 0x00, 0x80, 0x3F] };
if (!CurveParserService.TryDecode(s16LeRule, testFrame, out var s16LeVal) || Math.Abs(s16LeVal - (-2)) > 1e-9)
    throw new InvalidOperationException($"s16 LE 解析失败，实际：{s16LeVal}");

if (!CurveParserService.TryCompile("488", "2-3", "有符号整型", "大端", out var s16BeRule, out err))
    throw new InvalidOperationException($"s16 BE 编译失败：{err}");
if (!CurveParserService.TryDecode(s16BeRule, testFrame, out var s16BeVal) || Math.Abs(s16BeVal - (-257)) > 1e-9)
    throw new InvalidOperationException($"s16 BE 解析失败，实际：{s16BeVal}");

if (!CurveParserService.TryCompile("488", "4-7", "浮点型", "小端", out var f32Rule, out err))
    throw new InvalidOperationException($"float32 LE 编译失败：{err}");
if (!CurveParserService.TryDecode(f32Rule, testFrame, out var f32Val) || Math.Abs(f32Val - 1.0) > 1e-6)
    throw new InvalidOperationException($"float32 LE 解析失败，实际：{f32Val}");

if (CurveParserService.TryCompile("488", "0-1", "浮点型", "小端", out _, out _))
    throw new InvalidOperationException("2 字节浮点型应被拒绝。");

// 8 字节筛选测试（例如仅匹配 00 05 ...）
if (!CurveParserService.TryCompile("0x488", "2-3", "无符号整型", "大端", out var filteredRule, out err, "00 05 * * * * * *", 0.1))
    throw new InvalidOperationException($"字节筛选编译失败：{err}");
var matchFrame = new CanFrame { Id = 0x488, Data = [0x00, 0x05, 0x01, 0x2C, 0x00, 0x00, 0x00, 0x00] };
var mismatchFrame = new CanFrame { Id = 0x488, Data = [0x00, 0x04, 0x01, 0x2C, 0x00, 0x00, 0x00, 0x00] };
if (!CurveParserService.TryDecode(filteredRule, matchFrame, out var filteredVal) || Math.Abs(filteredVal - 30.0) > 1e-9)
    throw new InvalidOperationException($"匹配帧应解析成功（300*0.1=30），实际：{filteredVal}");
if (CurveParserService.TryDecode(filteredRule, mismatchFrame, out _))
    throw new InvalidOperationException("不匹配筛选字节的帧应被过滤。");

var xs = Enumerable.Range(0, 1000).Select(i => i * 0.01).ToList();
var ys = Enumerable.Range(0, 1000).Select(i => i == 500 ? 999.0 : i == 501 ? -999.0 : Math.Sin(i * 0.05)).ToList();
var (dx, dy) = CurveParserService.Downsample(xs, ys, 0, xs.Count, 120);
if (dx.Length > 124 || !dy.Contains(999.0) || !dy.Contains(-999.0))
    throw new InvalidOperationException($"降采样未保留极值或点数超限：{dx.Length}");

Console.WriteLine($"PASS: 曲线解析（Int/UInt/Float, LE/BE）与峰谷保留降采样（{xs.Count} -> {dx.Length} 点）验证通过。");

// 数据导出测试（原始 CAN XLSX + 曲线多工作表 XLSX + 曲线 CSV）
var outDir = Path.GetDirectoryName(output)!;
var rawXlsx = Path.Combine(outDir, "raw-export-test.xlsx");
var curveXlsx = Path.Combine(outDir, "curve-export-test.xlsx");
var curveCsv = Path.Combine(outDir, "curve-export-test.csv");
var rawCount = await DataExportService.ExportRawFramesXlsxAsync(rawXlsx, [testFrame]);
var exportSeries = new[]
{
    new CurveExportSeries("转速/rpm", [(0.0, 100.0), (0.1, 200.5)], Scale: 0.1, ColorHex: "#2563EB", UsePointAxis: false),
    new CurveExportSeries("电流", [(0.0, -2.0), (1.0, 3.25)], Scale: 1.0, ColorHex: "#E87919", UsePointAxis: true)
};
var curveXlsxCount = await DataExportService.ExportCurvesXlsxAsync(curveXlsx, exportSeries);
var curveCsvCount = await DataExportService.ExportCurvesCsvAsync(curveCsv, exportSeries);
if (rawCount != 1 || !File.Exists(rawXlsx) || curveXlsxCount != 4 || !File.Exists(curveXlsx) || curveCsvCount != 4 || !File.Exists(curveCsv))
    throw new InvalidOperationException("数据导出测试失败。");

// 校验曲线 XLSX 内的折线图、横轴标题、缩放值标题及 XML 合法性
using (var zip = System.IO.Compression.ZipFile.OpenRead(curveXlsx))
{
    var expectedEntries = new[]
    {
        "xl/worksheets/sheet1.xml",
        "xl/worksheets/_rels/sheet1.xml.rels",
        "xl/drawings/drawing1.xml",
        "xl/drawings/_rels/drawing1.xml.rels",
        "xl/charts/chart1.xml",
        "xl/worksheets/sheet2.xml",
        "xl/worksheets/_rels/sheet2.xml.rels",
        "xl/drawings/drawing2.xml",
        "xl/drawings/_rels/drawing2.xml.rels",
        "xl/charts/chart2.xml"
    };
    foreach (var name in expectedEntries)
    {
        var entry = zip.GetEntry(name) ?? throw new InvalidOperationException($"缺少 XLSX 组件：{name}");
        using var sr = new StreamReader(entry.Open());
        _ = System.Xml.Linq.XDocument.Parse(sr.ReadToEnd());
    }
    using var s1Reader = new StreamReader(zip.GetEntry("xl/worksheets/sheet1.xml")!.Open());
    var s1Xml = s1Reader.ReadToEnd();
    if (!s1Xml.Contains("缩放值 (×0.1)", StringComparison.Ordinal) || !s1Xml.Contains("采样时间 (s)", StringComparison.Ordinal))
        throw new InvalidOperationException("sheet1 表头未正确反映时间轴与缩放值。");
    using var s2Reader = new StreamReader(zip.GetEntry("xl/worksheets/sheet2.xml")!.Open());
    var s2Xml = s2Reader.ReadToEnd();
    if (!s2Xml.Contains("原始值", StringComparison.Ordinal) || !s2Xml.Contains("采样点数", StringComparison.Ordinal))
        throw new InvalidOperationException("sheet2 表头未正确反映点数轴与原始值。");
    using var c1Reader = new StreamReader(zip.GetEntry("xl/charts/chart1.xml")!.Open());
    var c1Xml = c1Reader.ReadToEnd();
    if (!c1Xml.Contains("<c:lineChart>", StringComparison.Ordinal) ||
        !c1Xml.Contains("!$A$3:$A$4", StringComparison.Ordinal) ||
        !c1Xml.Contains("!$B$3:$B$4", StringComparison.Ordinal) ||
        !c1Xml.Contains("2563EB", StringComparison.Ordinal) ||
        !c1Xml.Contains("<a:prstDash val=\"dash\"/>", StringComparison.Ordinal))
        throw new InvalidOperationException("chart1 折线图 XML 内容异常。");
}

Console.WriteLine($"PASS: 数据导出验证通过（原始 XLSX {rawCount} 帧，曲线 XLSX {curveXlsxCount} 点含折线图，曲线 CSV {curveCsvCount} 点）。");

// INI 全量配置导入导出往返测试
var iniPath = Path.Combine(outDir, "config-roundtrip.ini");
var expectedSettings = new AppSettings
{
    WindowWidth = 1366,
    WindowHeight = 820,
    WindowLeft = 40,
    WindowTop = 50,
    IsMaximized = true,
    DarkMode = true,
    DriverTag = "Simulation",
    DeviceIndex = 1,
    DeviceSerialNumber = "SN-12345",
    Channel = 1,
    Bitrate = 250000,
    ListenOnly = true,
    HideTxFrames = true,
    HideRxFrames = false,
    CurveMode = true,
    CurveFollowLatest = false,
    SearchFilter = "488",
    AutoScroll = false,
    PauseDisplay = true,
    SendId = "603",
    SendData = "40 00 61 00",
    SendExtended = true,
    SendRemote = false,
    SendIntervalMs = "200",
    OperationTabIndex = 1,
    AdvancedRepeat = "3",
    AdvancedFrameGapMs = "20",
    AdvancedBatchGapMs = "50",
    AdvancedFilterEnabled = true,
    AdvancedFilterItems = [new AdvancedFilterItem { FrameFormat = "扩展帧", FrameType = "数据帧", Id = "0CFF27EE" }],
    AdvancedItems = [new AdvancedSendItem { Sequence = 1, Enabled = true, FrameFormat = "标准帧", FrameType = "数据帧", Id = "488", Data = "00 05 01 02", Note = "测试备注\\含斜杠" }],
    CurveItems = [new CurveSeriesConfig { Key = "k1", Enabled = true, Name = "转速", IdHex = "0x488", ByteFilter = "00 05 * * * * * *", ByteRange = "2-3", DataType = "有符号整型", ByteOrder = "大端", Scale = 0.01, ColorHex = "#E87919" }]
};
ConfigIniService.Save(iniPath, expectedSettings);
var loadedSettings = ConfigIniService.Load(iniPath);
if (loadedSettings.Bitrate != 250000 || loadedSettings.Channel != 1 || !loadedSettings.ListenOnly ||
    loadedSettings.SearchFilter != "488" || !loadedSettings.CurveMode ||
    loadedSettings.CurveItems?.Count != 1 || loadedSettings.CurveItems[0].ByteFilter != "00 05 * * * * * *" ||
    Math.Abs(loadedSettings.CurveItems[0].Scale - 0.01) > 1e-12 ||
    loadedSettings.CurveItems[0].Name != "转速" || loadedSettings.AdvancedItems[0].Note != "测试备注\\含斜杠")
    throw new InvalidOperationException("INI 全量配置往返测试失败。");

Console.WriteLine($"PASS: INI 全量配置导入导出往返成功。文件：{iniPath}");

// DBC 解析与 Intel / Motorola 编解码测试
const string sampleDbc = """
VERSION "1.0"
BU_: VCU MCU

BO_ 385 MotorStatus: 8 MCU
 SG_ MotorSpeed : 0|16@1- (0.5,-1000) [-1000|30000] "rpm" VCU
 SG_ MotorState : 16|4@1+ (1,0) [0|15] "" VCU
 SG_ BusVoltage : 31|16@0+ (0.1,0) [0|1000] "V" VCU

BO_ 2566853118 ExtDiag: 8 VCU
 SG_ MuxIdx M : 0|8@1+ (1,0) [0|255] "" MCU
 SG_ TempA m1 : 8|8@1- (1,-40) [-40|215] "degC" MCU
 SG_ TempB m2 : 8|8@1- (1,-40) [-40|215] "degC" MCU

VAL_ 385 MotorState 0 "Idle" 1 "Running" 2 "Fault" ;
CM_ BO_ 385 "电机状态报文";
CM_ SG_ 385 MotorSpeed "电机当前转速";
BA_ "GenMsgCycleTime" BO_ 385 100;
""";

var dbc = DbcService.Parse(sampleDbc, "test.dbc");
if (dbc.Messages.Count != 2 || dbc.SignalCount != 6)
    throw new InvalidOperationException($"DBC 解析数量异常：msg={dbc.Messages.Count}, sig={dbc.SignalCount}");

var motorMsg = dbc.FindMessage(0x181, extended: false) ?? throw new InvalidOperationException("未找到 0x181 报文。");
if (motorMsg.CycleTimeMs != 100 || motorMsg.Comment != "电机状态报文")
    throw new InvalidOperationException("DBC 周期或报文备注解析失败。");

var encoded = DbcService.EncodeMessage(motorMsg, new Dictionary<string, double>
{
    ["MotorSpeed"] = 1500.0,
    ["MotorState"] = 1.0,
    ["BusVoltage"] = 48.5
});
var motorFrame = new CanFrame { Id = 0x181, Extended = false, Data = encoded };
var decodedMotor = DbcService.DecodeFrame(dbc, motorFrame) ?? throw new InvalidOperationException("0x181 解码失败。");
var spdSig = decodedMotor.Signals.First(s => s.Signal.Name == "MotorSpeed");
var stateSig = decodedMotor.Signals.First(s => s.Signal.Name == "MotorState");
var voltSig = decodedMotor.Signals.First(s => s.Signal.Name == "BusVoltage");
if (Math.Abs(spdSig.PhysicalValue - 1500.0) > 1e-6)
    throw new InvalidOperationException($"MotorSpeed 往返异常：{spdSig.PhysicalValue}");
if (stateSig.ValueText != "Running (1)")
    throw new InvalidOperationException($"MotorState 值表映射异常：{stateSig.ValueText}");
if (Math.Abs(voltSig.PhysicalValue - 48.5) > 1e-6)
    throw new InvalidOperationException($"BusVoltage (Motorola) 往返异常：{voltSig.PhysicalValue}");

var extMsg = dbc.FindMessage(0x18FF11FE, extended: true) ?? throw new InvalidOperationException("未找到扩展帧 0x18FF11FE。");
var muxEncoded = DbcService.EncodeMessage(extMsg, new Dictionary<string, double> { ["MuxIdx"] = 2, ["TempB"] = 65 });
var muxDecoded = DbcService.DecodeFrame(dbc, new CanFrame { Id = 0x18FF11FE, Extended = true, Data = muxEncoded })
    ?? throw new InvalidOperationException("扩展帧多路复用解码失败。");
if (muxDecoded.Signals.Any(s => s.Signal.Name == "TempA"))
    throw new InvalidOperationException("多路复用 m1 不应在 MuxIdx=2 时出现。");
var tempB = muxDecoded.Signals.First(s => s.Signal.Name == "TempB");
if (Math.Abs(tempB.PhysicalValue - 65) > 1e-6)
    throw new InvalidOperationException($"TempB 往返异常：{tempB.PhysicalValue}");

Console.WriteLine($"PASS: DBC 解析与编解码（Intel/Motorola、值表、扩展帧、多路复用）验证通过。");

// 高级筛选：缓存、DBC、手动输入应使用相同的帧标识。
var faultFrame = new CanFrame { Id = 0x580 };
var remoteFault = faultFrame with { Remote = true };
var extendedFault = faultFrame with { Extended = true };
var manualFilter = new AdvancedFilterItem { Id = "0x0580" };
var choices = AdvancedFilterService.Candidates(
    [faultFrame, faultFrame, remoteFault, extendedFault],
    [new DbcMessage { Id = 0x580 }, new DbcMessage { Id = 0x594 }], [manualFilter]).ToList();
if (choices.Count != 3 || choices.Any(i => i.Enabled) || choices.Last().Id != "594")
    throw new InvalidOperationException("高级筛选候选 ID 去重、排序或默认状态错误。");
var filterService = new AdvancedFilterService();
choices.Last().Enabled = true;
filterService.Compile([manualFilter, .. choices]);
if (filterService.Count != 2 || !filterService.Matches(faultFrame) ||
    !filterService.Matches(new CanFrame { Id = 0x594 }) || filterService.Matches(remoteFault) ||
    filterService.Matches(extendedFault) || filterService.Matches(new CanFrame { Id = 0x614 }))
    throw new InvalidOperationException("高级筛选多选或帧类型匹配错误。");
filterService.Compile([new AdvancedFilterItem { FrameType = "远程帧" }]);
if (!filterService.Matches(remoteFault) || filterService.Matches(faultFrame) ||
    FilterKey.TryParse(new AdvancedFilterItem { Id = "800" }, out _) ||
    FilterKey.TryParse(new AdvancedFilterItem { Id = "0x" }, out _) ||
    FilterKey.TryParse(new AdvancedFilterItem { FrameFormat = "扩展帧", Id = "20000000" }, out _))
    throw new InvalidOperationException("高级筛选通配或范围校验错误。");
var filterPath = Path.ChangeExtension(output, ".filter.ini");
ConfigIniService.Save(filterPath, new AppSettings { AdvancedFilterEnabled = true, AdvancedFilterItems = choices });
var restoredFilters = ConfigIniService.Load(filterPath).AdvancedFilterItems!;
if (!restoredFilters.Select(i => i.Enabled).SequenceEqual(choices.Select(i => i.Enabled)))
    throw new InvalidOperationException("INI 勾选状态往返错误。");
File.WriteAllText(filterPath, "[AdvancedFilter]\nEnabled=True\nCount=1\n[AdvancedFilter.0]\nId=580\n");
if (ConfigIniService.Load(filterPath).AdvancedFilterItems?.Single().Enabled != true)
    throw new InvalidOperationException("旧版 INI 筛选条件应默认启用。");
Console.WriteLine("PASS: 高级筛选候选 ID、多选、通配、帧类型和 INI 兼容性验证通过。");

await UpdateTests.RunAsync(args.Length == 2 && args[0] == "--package" ? args[1] : null);
