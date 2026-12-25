#:property PublishAot=false
using System.Globalization;
using System.IO.Compression;
using System.Text.Json;

CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
if (args.Length != 3)
{
    Console.Error.WriteLine("Usage: dotnet compare-recorded-crane.cs -- <Duck MCAP> <dataset-v1 directory> <output directory>");
    return 2;
}

const long MaximumInterpolationNs = 120_000_000;
string original = args[0], dataset = args[1], output = args[2];
Directory.CreateDirectory(output);
string resultPath = Path.Combine(output, "all-comparison.csv");
if (File.Exists(resultPath) || File.Exists(Path.Combine(output, "candidate-intervals.csv")))
    throw new IOException("Output already exists.");

var matched = File.ReadLines(Path.Combine(dataset, "pairing-manifest.csv"))
    .Skip(1).Select(line => line.Split(','))
    .Where(row => row.Length > 17 && row[12] == "identity")
    .ToDictionary(row => row[0], row => double.TryParse(row[16], out var ms) ? ms : 0);
var ros = CsvGz("ros-vision-samples.csv.gz")
    .Where(row => matched.ContainsKey(row[0]) && row[3] != "0")
    .Select(row => new Ros(row[0], long.Parse(row[2]), long.Parse(row[3]),
        row[4] + ":" + row[6], double.Parse(row[7]) * 1000, double.Parse(row[8]) * 1000))
    .ToList();
var keys = ros.Select(x => x.Key).ToHashSet();

var raw = new Dictionary<string, List<long>>();
foreach (var row in CsvGz("vision-observations.csv.gz"))
{
    string key = row[4] + ":" + row[5];
    if (!keys.Contains(key)) continue;
    if (!raw.TryGetValue(key, out var timestamps)) raw[key] = timestamps = [];
    timestamps.Add(long.Parse(row[1]));
}
foreach (var timestamps in raw.Values) timestamps.Sort();

// Record channel 6 of the original Duck session contains internal tracker update results.
// The input format is an unchunked session MCAP; a partial final record is ignored.
var duck = new Dictionary<string, List<Sample>>();
long frames = 0, relevant = 0, incomplete = 0;
using (var file = new FileStream(original, FileMode.Open, FileAccess.Read, FileShare.Read,
           1024 * 1024, FileOptions.SequentialScan))
using (var reader = new BinaryReader(file))
{
    byte[] expectedMagic = [137, 77, 67, 65, 80, 48, 13, 10];
    if (!reader.ReadBytes(8).SequenceEqual(expectedMagic))
        throw new InvalidDataException("MCAP magic does not match.");
    bool confirmedChannel = false;
    while (file.Position + 9 <= file.Length)
    {
        byte op = reader.ReadByte();
        ulong length = reader.ReadUInt64();
        if (length > (ulong)(file.Length - file.Position))
        {
            incomplete++;
            break;
        }
        long end = file.Position + (long)length;
        if (op == 4)
        {
            ushort channel = reader.ReadUInt16();
            reader.ReadUInt16();
            uint topicLength = reader.ReadUInt32();
            string topic = System.Text.Encoding.UTF8.GetString(reader.ReadBytes((int)topicLength));
            if (channel == 6)
            {
                if (topic != "/tracker/update_result")
                    throw new InvalidDataException("Channel 6 is not the expected tracker output.");
                confirmedChannel = true;
            }
        }
        if (op == 6)
            throw new InvalidDataException("Chunked MCAP is not supported by this analysis.");
        if (op == 5 && length >= 22)
        {
            ushort channel = reader.ReadUInt16();
            reader.ReadUInt32();
            long recorded = reader.ReadInt64();
            reader.ReadUInt64();
            if (channel == 6)
            {
                if (!confirmedChannel)
                    throw new InvalidDataException("Tracker result channel declaration is missing.");
                using var document = JsonDocument.Parse(reader.ReadBytes((int)(end - file.Position)));
                foreach (var frame in document.RootElement.GetProperty("frames").EnumerateArray())
                {
                    long captureTime = frame.GetProperty("dataTimestampNs").GetInt64();
                    frames++;
                    foreach (var robot in frame.GetProperty("robots").EnumerateArray())
                    {
                        string? team = robot.GetProperty("team").GetInt32() switch
                        {
                            1 => "yellow", 2 => "blue", _ => null
                        };
                        if (team is null) continue;
                        string key = team + ":" + robot.GetProperty("robotId").GetInt32();
                        if (!keys.Contains(key)) continue;
                        if (!duck.TryGetValue(key, out var history)) duck[key] = history = [];
                        history.Add(new Sample(captureTime, recorded,
                            robot.GetProperty("xMm").GetDouble(), robot.GetProperty("yMm").GetDouble()));
                        relevant++;
                    }
                }
            }
        }
        file.Position = end;
    }
}
var capture = duck.ToDictionary(x => x.Key,
    x => x.Value.OrderBy(s => s.Capture).ThenBy(s => s.Receipt).ToArray());
var receipt = duck.ToDictionary(x => x.Key,
    x => x.Value.OrderBy(s => s.Receipt).ThenBy(s => s.Capture).ToArray());

using (var writer = new StreamWriter(resultPath))
{
    writer.WriteLine("bag,team_id,ros_vision_ns,ros_world_ns,ros_x_mm,ros_y_mm,capture_error_mm,capture_duck_x_mm,capture_duck_y_mm,capture_bracket_ms,independent_shift_ms,shift_capture_error_mm,receipt_error_mm,receipt_duck_x_mm,receipt_duck_y_mm,receipt_bracket_ms,latest_duck_age_ms,latest_duck_capture_age_ms,latest_duck_error_mm,raw_prev_age_ms,raw_next_ms");
    foreach (var observation in ros)
    {
        if (!capture.TryGetValue(observation.Key, out var captureSamples)) continue;
        var receiptSamples = receipt[observation.Key];
        var captureResult = Interpolate(captureSamples, observation.Vision, observation, byReceipt: false);
        var receiptResult = Interpolate(receiptSamples, observation.Vision, observation, byReceipt: true);
        var shiftedResult = Interpolate(captureSamples,
            observation.Vision + (long)(matched[observation.Bag] * 1e6), observation, byReceipt: false);

        int previousIndex = After(receiptSamples, observation.Vision, byReceipt: true) - 1;
        var previous = previousIndex >= 0 ? receiptSamples[previousIndex] : default;
        double age = previousIndex >= 0 ? (observation.Vision - previous.Receipt) / 1e6 : double.NaN;
        double captureAge = previousIndex >= 0 ? (observation.Vision - previous.Capture) / 1e6 : double.NaN;
        double heldError = previousIndex >= 0
            ? double.Hypot(observation.X - previous.X, observation.Y - previous.Y) : double.NaN;
        double rawBefore = double.NaN, rawAfter = double.NaN;
        if (raw.TryGetValue(observation.Key, out var timestamps))
        {
            int index = timestamps.BinarySearch(observation.Vision);
            if (index >= 0) { rawBefore = 0; rawAfter = 0; }
            else
            {
                index = ~index;
                if (index > 0) rawBefore = (observation.Vision - timestamps[index - 1]) / 1e6;
                if (index < timestamps.Count) rawAfter = (timestamps[index] - observation.Vision) / 1e6;
            }
        }
        writer.WriteLine(string.Join(",", observation.Bag, observation.Key, observation.Vision,
            observation.World, observation.X, observation.Y, captureResult.Error, captureResult.X,
            captureResult.Y, captureResult.BracketMs, matched[observation.Bag], shiftedResult.Error,
            receiptResult.Error, receiptResult.X, receiptResult.Y, receiptResult.BracketMs,
            age, captureAge, heldError, rawBefore, rawAfter));
    }
}
Console.WriteLine($"matchedBags={matched.Count} ROS rows={ros.Count} keys={keys.Count} Duck frames={frames} Duck robot rows={relevant} trailingIncomplete={incomplete}");

var comparable = File.ReadLines(resultPath).Skip(1).Select(line => line.Split(','))
    .Select(row => new Difference(row[0], row[1], long.Parse(row[2]),
        double.Parse(row[6]), double.Parse(row[11]), double.Parse(row[12])))
    .Where(row => double.IsFinite(row.Capture) && double.IsFinite(row.Shifted)
        && double.IsFinite(row.Receipt)).ToArray();
var largeDifferences = comparable.Where(row => row.Common >= 100).ToArray();
var intervals = new List<(Difference Start, long End, int Count, double Peak)>();
foreach (var group in largeDifferences.GroupBy(row => (row.Bag, row.Key)))
{
    Difference? start = null;
    long end = 0;
    int count = 0;
    double peak = 0;
    foreach (var row in group.OrderBy(row => row.Time))
    {
        if (start is not null && row.Time - end > 250_000_000)
        {
            intervals.Add((start, end, count, peak));
            start = null;
            count = 0;
            peak = 0;
        }
        start ??= row;
        end = row.Time;
        count++;
        peak = Math.Max(peak, row.Common);
    }
    if (start is not null) intervals.Add((start, end, count, peak));
}
using (var writer = new StreamWriter(Path.Combine(output, "candidate-intervals.csv")))
{
    writer.WriteLine("bag,team_id,first_ns,last_ns,samples,peak_common_mm");
    foreach (var item in intervals.OrderByDescending(item => item.Peak))
        writer.WriteLine(string.Join(",", item.Start.Bag, item.Start.Key, item.Start.Time,
            item.End, item.Count, item.Peak));
}
Console.WriteLine($"comparable={comparable.Length} allAxes100mm={largeDifferences.Length} intervals={intervals.Count} multipleSamples={intervals.Count(i => i.Count > 1)}");
return 0;

IEnumerable<string[]> CsvGz(string name)
{
    using var stream = new GZipStream(File.OpenRead(Path.Combine(dataset, name)), CompressionMode.Decompress);
    using var reader = new StreamReader(stream);
    reader.ReadLine();
    while (reader.ReadLine() is string line) yield return line.Split(',');
}

static int After(Sample[] samples, long time, bool byReceipt)
{
    int low = 0, high = samples.Length;
    while (low < high)
    {
        int mid = (low + high) / 2;
        if ((byReceipt ? samples[mid].Receipt : samples[mid].Capture) <= time) low = mid + 1;
        else high = mid;
    }
    return low;
}

static (double Error, double X, double Y, double BracketMs) Interpolate(
    Sample[] samples, long time, Ros observation, bool byReceipt)
{
    int index = After(samples, time, byReceipt);
    if (index == 0 || index == samples.Length)
        return (double.NaN, double.NaN, double.NaN, double.NaN);
    var before = samples[index - 1];
    var after = samples[index];
    long start = byReceipt ? before.Receipt : before.Capture;
    long end = byReceipt ? after.Receipt : after.Capture;
    if (end - start > MaximumInterpolationNs || end <= start)
        return (double.NaN, double.NaN, double.NaN, (end - start) / 1e6);
    double ratio = (double)(time - start) / (end - start);
    double x = before.X + ratio * (after.X - before.X);
    double y = before.Y + ratio * (after.Y - before.Y);
    return (double.Hypot(observation.X - x, observation.Y - y), x, y, (end - start) / 1e6);
}

record Ros(string Bag, long World, long Vision, string Key, double X, double Y);
readonly record struct Sample(long Capture, long Receipt, double X, double Y);


record Difference(string Bag, string Key, long Time, double Capture, double Shifted, double Receipt)
{
    public double Common => Math.Min(Capture, Math.Min(Shifted, Receipt));
}
