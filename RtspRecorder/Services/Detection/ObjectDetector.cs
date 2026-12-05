using Microsoft.ML.OnnxRuntime;

namespace RtspRecorder.Services.Detection;

/// <summary>
/// Finds people, vehicles and animals in a frame with the YOLOX-S model (Apache-2.0, trained on COCO), run by
/// ONNX Runtime on the graphics card (DirectML) when possible, otherwise on the CPU. Frames come in already
/// scaled by FFmpeg: the picture fits into <see cref="InputSize"/> x <see cref="InputSize"/> at the top-left,
/// the rest is grey (as the model was trained).
/// </summary>
public sealed class ObjectDetector : IDisposable
{
    public const int InputSize = 640;
    private const int Values = 85;                  // x, y, w, h, objectness, 80 class scores
    private static readonly int[] Strides = [8, 16, 32];

    private readonly InferenceSession _session;
    private readonly string _inputName;
    private readonly float[] _input = new float[3 * InputSize * InputSize];
    private readonly long[] _shape = [1, 3, InputSize, InputSize];
    private readonly object _lock = new();
    private readonly RunOptions _runOptions = new();

    /// <summary>The model file shipped with the app.</summary>
    public static string DefaultModelPath => Path.Combine(AppContext.BaseDirectory, "Models", "yolox_s.onnx");

    public ObjectDetector(string modelPath, bool useGraphicsCard)
    {
        if (useGraphicsCard)
        {
            try
            {
                var gpu = new SessionOptions { EnableMemoryPattern = false, ExecutionMode = ExecutionMode.ORT_SEQUENTIAL };
                gpu.AppendExecutionProvider_DML(0);
                _session = new InferenceSession(modelPath, gpu);
                Device = "the graphics card";
                UsesGraphicsCard = true;
            }
            catch
            {
                // No DirectX 12 graphics (or a driver problem): the CPU does it.
            }
        }
        if (_session == null)
        {
            var cpu = new SessionOptions { IntraOpNumThreads = Math.Max(1, Math.Min(4, Environment.ProcessorCount / 2)) };
            _session = new InferenceSession(modelPath, cpu);
            Device = "the CPU";
        }
        _inputName = _session.InputMetadata.Keys.First();
    }

    /// <summary>"the graphics card" or "the CPU".</summary>
    public string Device { get; } = "the CPU";

    public bool UsesGraphicsCard { get; }

    /// <summary>Share of the picture's width each half covers when it's analysed in two halves (they overlap in the middle).</summary>
    public const float HalfWidth = 0.575f;

    /// <summary>
    /// The size to decode frames at. In two halves, each half is as big as the model takes, which gives distant
    /// people and vehicles nearly twice the detail.
    /// </summary>
    public static (int Width, int Height) FrameSize(int videoWidth, int videoHeight, bool halves)
    {
        double width = halves ? videoWidth * HalfWidth : videoWidth;
        double scale = Math.Min(1.0, Math.Min(InputSize / width, (double)InputSize / videoHeight));
        int w = Math.Max(2, (int)Math.Floor(videoWidth * scale / 2) * 2);
        int h = Math.Max(2, (int)Math.Floor(videoHeight * scale / 2) * 2);
        return (w, h);
    }

    /// <summary>
    /// Objects in a frame of <paramref name="width"/> x <paramref name="height"/> BGR pixels (sized by
    /// <see cref="FrameSize"/>). Boxes come back as shares of the picture.
    /// </summary>
    public List<Detection> Detect(ReadOnlySpan<byte> bgr, int width, int height, bool halves, float minScore)
    {
        if (!halves) return DetectRegion(bgr, width, height, 0, width, minScore);

        int half = Math.Min(InputSize, (int)Math.Ceiling(width * HalfWidth));
        var found = DetectRegion(bgr, width, height, 0, half, minScore);
        found.AddRange(DetectRegion(bgr, width, height, width - half, half, minScore));

        // Something in the overlap is found in both halves; one that crosses a half's inner edge is cut off
        // there. Keep the best, most complete box.
        float leftEdge = (float)half / width, rightEdge = 1 - leftEdge;
        bool Cut(Detection d) => Math.Abs(d.Box.Right - leftEdge) < 0.004f || Math.Abs(d.Box.X - rightEdge) < 0.004f;
        var kept = new List<Detection>();
        foreach (var d in found.OrderBy(Cut).ThenByDescending(d => d.Score))
        {
            bool duplicate = kept.Any(k => k.Category == d.Category &&
                (k.Box.IntersectionOverUnion(d.Box) > 0.45f || (Cut(d) && Covered(d.Box, k.Box) > 0.6f)));
            if (!duplicate) kept.Add(d);
        }
        return kept;
    }

    /// <summary>
    /// Adds what was found in a close-up of <paramref name="area"/> (boxes as shares of the close-up) to what was
    /// found in the whole picture. Each object comes from one of the two only, so its box doesn't jump between two
    /// versions of it (a parked car would look like it moved): a vehicle wholly inside the area from the close-up,
    /// anything the close-up cuts off at its edge from the whole picture. The same object found in both counts once.
    /// </summary>
    public static List<Detection> WithCloseUp(List<Detection> whole, List<Detection> closeUp, NormBox area)
    {
        const float margin = 0.005f;
        bool inside(NormBox b) => b.X >= area.X + margin && b.Right <= area.Right - margin
                                  && b.Y >= area.Y + margin && b.Bottom <= area.Bottom - margin;
        bool cutOff(NormBox b) => b.X < margin || b.Right > 1 - margin || b.Y < margin || b.Bottom > 1 - margin;

        // People and animals the close-up misses are kept; vehicles must keep one steady box.
        var merged = whole.Where(d => d.Category != DetectionCategory.Vehicle || !inside(d.Box)).ToList();
        foreach (var d in closeUp)
        {
            if (cutOff(d.Box)) continue;
            var box = new NormBox(area.X + d.Box.X * area.W, area.Y + d.Box.Y * area.H, d.Box.W * area.W, d.Box.H * area.H);
            int same = merged.FindIndex(o => o.Category == d.Category &&
                (o.Box.IntersectionOverUnion(box) > 0.45f || Covered(box, o.Box) > 0.6f || Covered(o.Box, box) > 0.6f));
            if (same < 0) merged.Add(d with { Box = box });
            else if (merged[same].Score < d.Score) merged[same] = d with { Box = box };
        }
        return merged;
    }

    /// <summary>How much of <paramref name="a"/> lies inside <paramref name="b"/>.</summary>
    private static float Covered(NormBox a, NormBox b)
    {
        float ix = Math.Max(0, Math.Min(a.Right, b.Right) - Math.Max(a.X, b.X));
        float iy = Math.Max(0, Math.Min(a.Bottom, b.Bottom) - Math.Max(a.Y, b.Y));
        return a.W * a.H <= 0 ? 0 : ix * iy / (a.W * a.H);
    }

    /// <summary>Runs the model on the columns <paramref name="x0"/>..+<paramref name="regionWidth"/> of the frame.</summary>
    private List<Detection> DetectRegion(ReadOnlySpan<byte> bgr, int width, int height, int x0, int regionWidth, float minScore)
    {
        lock (_lock)
        {
            // Copy the region to the top-left of the model's square input; the rest is grey (114), as in training.
            int plane = InputSize * InputSize;
            Array.Fill(_input, 114f);
            int rows = Math.Min(height, InputSize), cols = Math.Min(regionWidth, InputSize);
            for (int y = 0; y < rows; y++)
            {
                int src = (y * width + x0) * 3, dst = y * InputSize;
                for (int x = 0; x < cols; x++, src += 3, dst++)
                {
                    _input[dst] = bgr[src];
                    _input[plane + dst] = bgr[src + 1];
                    _input[2 * plane + dst] = bgr[src + 2];
                }
            }

            using var input = OrtValue.CreateTensorValueFromMemory(_input, _shape);
            using var outputs = _session.Run(_runOptions, [_inputName], [input], _session.OutputNames);
            var raw = outputs[0].GetTensorDataAsSpan<float>();
            // Boxes in region pixels -> shares of the whole picture.
            return Decode(raw, cols, rows, minScore)
                .Select(d => d with
                {
                    Box = new NormBox((d.Box.X * cols + x0) / width, d.Box.Y, d.Box.W * cols / width, d.Box.H),
                })
                .ToList();
        }
    }

    private static List<Detection> Decode(ReadOnlySpan<float> raw, int width, int height, float minScore)
    {
        var found = new List<(int Class, Detection Det)>();
        int row = 0;
        foreach (var stride in Strides)
        {
            int grid = InputSize / stride;
            for (int gy = 0; gy < grid; gy++)
            {
                for (int gx = 0; gx < grid; gx++, row++)
                {
                    var v = raw.Slice(row * Values, Values);
                    float objectness = v[4];
                    if (objectness < minScore) continue;

                    int best = -1;
                    float bestScore = 0;
                    for (int c = 0; c < Values - 5; c++)
                    {
                        if (v[5 + c] > bestScore)
                        {
                            bestScore = v[5 + c];
                            best = c;
                        }
                    }
                    float score = objectness * bestScore;
                    if (score < minScore || Category(best) is not { } category) continue;

                    // YOLOX outputs offsets in grid cells and log sizes.
                    float cx = (v[0] + gx) * stride, cy = (v[1] + gy) * stride;
                    float w = MathF.Exp(v[2]) * stride, h = MathF.Exp(v[3]) * stride;
                    float x1 = Math.Clamp(cx - w / 2, 0, width), y1 = Math.Clamp(cy - h / 2, 0, height);
                    float x2 = Math.Clamp(cx + w / 2, 0, width), y2 = Math.Clamp(cy + h / 2, 0, height);
                    if (x2 - x1 < 2 || y2 - y1 < 2) continue;
                    var box = new NormBox(x1 / width, y1 / height, (x2 - x1) / width, (y2 - y1) / height);
                    found.Add((best, new Detection(category, score, box)));
                }
            }
        }

        // Overlapping boxes for the same thing: keep the most confident one.
        var kept = new List<(int Class, Detection Det)>();
        foreach (var d in found.OrderByDescending(f => f.Det.Score))
        {
            if (!kept.Any(k => k.Det.Category == d.Det.Category && k.Det.Box.IntersectionOverUnion(d.Det.Box) > 0.45f))
                kept.Add(d);
        }
        return kept.Select(k => k.Det).ToList();
    }

    /// <summary>COCO classes the app cares about.</summary>
    private static DetectionCategory? Category(int cocoClass) => cocoClass switch
    {
        0 => DetectionCategory.Person,
        2 or 3 or 5 or 7 => DetectionCategory.Vehicle,          // car, motorcycle, bus, truck
        15 or 16 or 17 or 18 or 19 or 21 => DetectionCategory.Animal, // cat, dog, horse, sheep, cow, bear
        _ => null,
    };

    public void Dispose()
    {
        _session.Dispose();
        _runOptions.Dispose();
    }
}
