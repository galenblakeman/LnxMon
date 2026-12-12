using System.Diagnostics;
using MonCore.Monitoring;

namespace MonCore.Linux;

public static class LinuxHeadlessRecording
{
    public static async Task<object> RecordAsync(string path, int durationSeconds, CancellationToken cancellationToken, string metric = "cpu")
    {
        path = RecordingPath(path);
        ValidateRecordingDuration(durationSeconds);
        var captureMetric = LinuxWatchOptions.ParseMetric(metric);
        var window = await LinuxLiveReports.SampleAsync(durationSeconds, cancellationToken);
        return SaveSampleWindow(path, captureMetric, window, cancellationToken);
    }

    private static string RecordingPath(string path)
    {
        path = LinuxSavedReports.IncidentPath(path);
        if (!Directory.Exists(Path.GetDirectoryName(path)))
            throw new DirectoryNotFoundException("The incident's output directory must exist.");
        if (File.Exists(path)) throw new IOException("The incident output file already exists.");
        return path;
    }

    private static void ValidateRecordingDuration(int durationSeconds)
    {
        if (durationSeconds is < 1 or > 300) throw new ArgumentOutOfRangeException(nameof(durationSeconds));
    }

    private static object SaveSampleWindow(string path, CaptureMetric captureMetric, LinuxLiveWindow window,
        CancellationToken cancellationToken)
    {
        var points = window.Samples.Select(sample => new IncidentObservation(sample, null, [], [], [])).ToArray();
        var peak = window.Samples.Select((sample, index) => (Value: CaptureRules.Value(captureMetric, sample), Index: index))
            .OrderByDescending(point => point.Value).First().Index;
        var recording = new IncidentRecording(IncidentRecording.CurrentVersion, Stopwatch.Frequency, points,
            captureMetric, peak);
        cancellationToken.ThrowIfCancellationRequested();
        recording.Save(path, false);
        return new
        {
            FileName = Path.GetFileName(path), Metric = captureMetric.ToString(), Observations = points.Length, SelectedIndex = peak,
            ObservedSeconds = window.Samples.Sum(sample => sample.IntervalSeconds),
            FirstUtc = window.Samples[0].Timestamp, LastUtc = window.Latest.Timestamp
        };
    }

    public static async Task<object> RecordAfterThresholdAsync(string path, string metric, double threshold, int hold,
        int deadlineSeconds, CancellationToken cancellationToken, string? target = null, bool user = false)
    {
        path = LinuxSavedReports.IncidentPath(path);
        if (File.Exists(path)) throw new IOException("The incident output file already exists.");
        var options = LinuxWatchOptions.Create(Path.GetDirectoryName(path)!, metric, threshold, hold, deadlineSeconds, 1, target, user);
        var result = await LinuxIncidentWatch.RunAsync(options, _ => { }, cancellationToken, destination: path);
        cancellationToken.ThrowIfCancellationRequested();
        return result;
    }

    public static object ExportCsv(string incidentPath, string destination, string mode)
    {
        var input = LinuxSavedReports.IncidentPath(incidentPath);
        destination = Path.GetFullPath(destination);
        if (!string.Equals(Path.GetExtension(destination), ".csv", StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("The export destination must have a .csv extension.");
        var directory = Path.GetDirectoryName(destination)!;
        if (!Directory.Exists(directory)) throw new DirectoryNotFoundException("The export directory must exist.");
        if (File.Exists(destination)) throw new IOException("The CSV output file already exists.");

        var kind = mode switch
        {
            "resources" => CsvExportKind.ResourceHistory,
            "processes" => CsvExportKind.ProcessSamples,
            _ => throw new ArgumentException("CSV kind must be resources or processes.")
        };
        var recording = IncidentRecording.Load(input);
        var points = recording.Observations.Select(row => row.Sample).ToArray();
        var temp = Path.Combine(directory, $".lnxmon-export-{Guid.NewGuid():N}.csv");
        try
        {
            CsvExport.Write(temp, kind, points, [], points.FirstOrDefault()?.Timestamp ?? default, 0, 0);
            File.Move(temp, destination);
        }
        finally
        {
            File.Delete(temp);
        }
        return new { FileName = Path.GetFileName(destination), Kind = mode, Observations = points.Length };
    }
}
