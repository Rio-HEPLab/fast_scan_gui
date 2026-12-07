using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using System.Threading;
using FAST_Scan.Core.Oscilloscope;
using Newtonsoft.Json;
using Newtonsoft.Json.Converters;

namespace FAST_Scan.Core.Recording
{
    public enum RecordingFormat
    {
        Binary,   // amostras cruas em .bin + metadados em .json
        Csv       // uma linha por frame, em volts (+ metadados em .json)
    }

    public class RecordingSettings
    {
        // Caminho completo, sem extensão. A data e a hora são acrescentadas ao nome.
        public string BasePath { get; set; }
        public RecordingFormat Format { get; set; } = RecordingFormat.Binary;

        // Número de frames a gravar; ao atingi-lo a aquisição termina. 0 = sem limite.
        public long MaxFrames { get; set; }
    }

    // Grava TODOS os frames de cada bloco adquirido (osciloscópio, simulador ou digitizer),
    // para reanálise posterior. Uma instância por aquisição; Write é chamado por uma thread só.
    //
    // Binário: <base>_signal.bin     amostras do canal medido, frames um após o outro
    //          <base>_trigger.bin    idem, canal do trigger digitalizado (se houver)
    //          <base>_xzero.bin      XZero de cada frame, float64 em segundos (se houver)
    //          <base>.json           metadados (escala, período de amostragem, configurações...)
    // CSV:     <base>_signal.csv     frame, [xzero_s], v0..v(n-1) em volts
    //          <base>_trigger.csv    frame, v0..v(n-1) em volts (se houver)
    //          <base>.json           metadados
    public sealed class WaveformRecorder : IDisposable
    {
        private const int BufferSize = 1 << 20;
        private const int ChunkFloats = 1 << 18;

        private readonly RecordingSettings settings;
        private readonly string sourceName;
        private readonly Dictionary<string, object> context;
        private readonly string basePath;

        private FileStream signalBin, triggerBin, xzeroBin;
        private StreamWriter signalCsv, triggerCsv;

        private bool started;
        private bool disposed;
        private DateTime startedAt;

        // Formato dos blocos, fixado no primeiro bloco.
        private int pointsPerFrame;
        private double samplePeriodSeconds;
        private double triggerIndex;
        private bool floatMode;
        private bool hasTrigger;
        private bool hasXZero;
        private double yMultiplier, yOffset, yZero;
        private double triggerYMultiplier, triggerYOffset, triggerYZero;
        private double saturationHighCode, saturationLowCode;

        private long frames;
        private long bytes;
        private int blocks;

        // 'context' vai para o JSON (configurações usadas na aquisição). Qualquer objeto serializável.
        public WaveformRecorder(RecordingSettings settings, string sourceName, Dictionary<string, object> context)
        {
            if (settings == null) throw new ArgumentNullException("settings");
            if (string.IsNullOrWhiteSpace(settings.BasePath)) throw new ArgumentException("Empty recording path.", "settings");
            this.settings = settings;
            this.sourceName = sourceName ?? "unknown";
            this.context = context ?? new Dictionary<string, object>();

            string stamp = DateTime.Now.ToString("yyyyMMdd_HHmmss", CultureInfo.InvariantCulture);
            string candidate = settings.BasePath + "_" + stamp;
            int suffix = 1;
            while (File.Exists(candidate + ".json"))
            {
                suffix++;
                candidate = settings.BasePath + "_" + stamp + "_" + suffix.ToString(CultureInfo.InvariantCulture);
            }
            basePath = candidate;
        }

        // Caminho base efetivo (com data e hora, sem extensão).
        public string BasePath { get { return basePath; } }
        public long FramesWritten { get { return Interlocked.Read(ref frames); } }
        public long BytesWritten { get { return Interlocked.Read(ref bytes); } }

        // True quando o limite de frames (MaxFrames) foi atingido.
        public bool LimitReached
        {
            get { return settings.MaxFrames > 0 && FramesWritten >= settings.MaxFrames; }
        }

        public string Describe()
        {
            return string.Format(CultureInfo.InvariantCulture, "{0} frames, {1:0.0} MB",
                FramesWritten, BytesWritten / 1048576.0);
        }

        // Grava os primeiros frames do bloco (todos, ou só até completar MaxFrames).
        // Devolve quantos frames foram gravados.
        public int Write(WaveformBlock block)
        {
            if (block == null) throw new ArgumentNullException("block");
            if (disposed) throw new ObjectDisposedException("WaveformRecorder");

            int count = block.FrameCount;
            if (settings.MaxFrames > 0)
                count = (int)Math.Min(count, settings.MaxFrames - FramesWritten);
            if (count <= 0) return 0;

            if (!started) Start(block);
            else CheckCompatible(block);

            if (settings.Format == RecordingFormat.Binary) WriteBinary(block, count);
            else WriteCsv(block, count);

            Interlocked.Add(ref frames, count);
            blocks++;
            return count;
        }

        // ------------------------------------------------------------------
        // Início: fixa o formato e abre os arquivos
        // ------------------------------------------------------------------
        private void Start(WaveformBlock block)
        {
            pointsPerFrame = block.PointsPerFrame;
            samplePeriodSeconds = block.XIncrementSeconds;
            triggerIndex = block.TriggerIndex;
            floatMode = block.Samples != null;
            hasTrigger = block.HasTriggerData;
            hasXZero = block.XZeroSeconds != null;
            yMultiplier = block.YMultiplier; yOffset = block.YOffset; yZero = block.YZero;
            triggerYMultiplier = block.TriggerYMultiplier; triggerYOffset = block.TriggerYOffset; triggerYZero = block.TriggerYZero;
            saturationHighCode = block.SaturationHighCode;
            saturationLowCode = block.SaturationLowCode;
            startedAt = DateTime.Now;

            Directory.CreateDirectory(Path.GetDirectoryName(basePath));

            if (settings.Format == RecordingFormat.Binary)
            {
                signalBin = OpenFile(basePath + "_signal.bin");
                if (hasTrigger) triggerBin = OpenFile(basePath + "_trigger.bin");
                if (hasXZero) xzeroBin = OpenFile(basePath + "_xzero.bin");
            }
            else
            {
                signalCsv = new StreamWriter(OpenFile(basePath + "_signal.csv"), new UTF8Encoding(false), BufferSize);
                signalCsv.WriteLine(CsvHeader(hasXZero));
                if (hasTrigger)
                {
                    triggerCsv = new StreamWriter(OpenFile(basePath + "_trigger.csv"), new UTF8Encoding(false), BufferSize);
                    triggerCsv.WriteLine(CsvHeader(false));
                }
            }

            started = true;
            WriteMetadata(false);   // já na partida: se o programa cair, o .json existe
        }

        private static FileStream OpenFile(string path)
        {
            return new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.Read, BufferSize);
        }

        private string CsvHeader(bool withXZero)
        {
            var sb = new StringBuilder("frame");
            if (withXZero) sb.Append(",xzero_s");
            for (int i = 0; i < pointsPerFrame; i++) sb.Append(",v").Append(i.ToString(CultureInfo.InvariantCulture));
            return sb.ToString();
        }

        // Todos os blocos de uma gravação precisam ter o mesmo formato (o arquivo guarda códigos crus).
        private void CheckCompatible(WaveformBlock block)
        {
            bool same =
                block.PointsPerFrame == pointsPerFrame &&
                (block.Samples != null) == floatMode &&
                block.HasTriggerData == hasTrigger &&
                (block.XZeroSeconds != null) == hasXZero &&
                Same(block.XIncrementSeconds, samplePeriodSeconds) &&
                Same(block.YMultiplier, yMultiplier) && Same(block.YOffset, yOffset) && Same(block.YZero, yZero) &&
                (!hasTrigger || (Same(block.TriggerYMultiplier, triggerYMultiplier) &&
                                 Same(block.TriggerYOffset, triggerYOffset) &&
                                 Same(block.TriggerYZero, triggerYZero)));
            if (!same)
                throw new InvalidOperationException("The block format (points, scale or sample period) changed during the recording.");
        }

        private static bool Same(double a, double b)
        {
            return a == b || Math.Abs(a - b) <= 1e-9 * Math.Max(Math.Abs(a), Math.Abs(b));
        }

        // ------------------------------------------------------------------
        // Binário
        // ------------------------------------------------------------------
        private void WriteBinary(WaveformBlock block, int count)
        {
            WriteSamples(signalBin, block.Samples, block.RawData, count);
            if (hasTrigger)
                WriteSamples(triggerBin, block.TriggerSamples, block.TriggerRawData, count);

            if (hasXZero)
            {
                byte[] data = new byte[count * sizeof(double)];
                Buffer.BlockCopy(block.XZeroSeconds, 0, data, 0, data.Length);
                xzeroBin.Write(data, 0, data.Length);
                Interlocked.Add(ref bytes, data.Length);
            }
        }

        // float32 (digitizer) ou 1 byte com sinal (osciloscópio), exatamente como chegou.
        private void WriteSamples(FileStream stream, float[] floats, byte[] raw, int frameCount)
        {
            long count = (long)frameCount * pointsPerFrame;

            if (floats != null)
            {
                if (floats.LongLength < count) throw new InvalidOperationException("Block with fewer samples than expected.");
                byte[] buffer = new byte[(int)Math.Min(count, ChunkFloats) * sizeof(float)];
                long done = 0;
                while (done < count)
                {
                    int n = (int)Math.Min(ChunkFloats, count - done);
                    Buffer.BlockCopy(floats, (int)(done * sizeof(float)), buffer, 0, n * sizeof(float));
                    stream.Write(buffer, 0, n * sizeof(float));
                    done += n;
                }
                Interlocked.Add(ref bytes, count * sizeof(float));
            }
            else
            {
                if (raw == null || raw.LongLength < count) throw new InvalidOperationException("Block with fewer samples than expected.");
                stream.Write(raw, 0, (int)count);
                Interlocked.Add(ref bytes, count);
            }
        }

        // ------------------------------------------------------------------
        // CSV (em volts, com a mesma conversão da análise)
        // ------------------------------------------------------------------
        private void WriteCsv(WaveformBlock block, int count)
        {
            double[] volts = new double[pointsPerFrame];
            var sb = new StringBuilder(pointsPerFrame * 10);
            long firstFrame = frames;

            for (int f = 0; f < count; f++)
            {
                long index = firstFrame + f;

                block.GetFrameVolts(f, volts);
                sb.Clear();
                sb.Append(index.ToString(CultureInfo.InvariantCulture));
                if (hasXZero) sb.Append(',').Append(block.XZeroSeconds[f].ToString("R", CultureInfo.InvariantCulture));
                AppendValues(sb, volts);
                signalCsv.WriteLine(sb.ToString());
                Interlocked.Add(ref bytes, sb.Length + 2);

                if (hasTrigger)
                {
                    block.GetTriggerFrameVolts(f, volts);
                    sb.Clear();
                    sb.Append(index.ToString(CultureInfo.InvariantCulture));
                    AppendValues(sb, volts);
                    triggerCsv.WriteLine(sb.ToString());
                    Interlocked.Add(ref bytes, sb.Length + 2);
                }
            }
        }

        private void AppendValues(StringBuilder sb, double[] volts)
        {
            for (int i = 0; i < volts.Length; i++)
                sb.Append(',').Append(volts[i].ToString("G7", CultureInfo.InvariantCulture));
        }

        // ------------------------------------------------------------------
        // Metadados (.json)
        // ------------------------------------------------------------------
        private void WriteMetadata(bool completed)
        {
            bool binary = settings.Format == RecordingFormat.Binary;

            var files = new Dictionary<string, object>();
            files["signal"] = Path.GetFileName(basePath) + (binary ? "_signal.bin" : "_signal.csv");
            if (hasTrigger) files["trigger"] = Path.GetFileName(basePath) + (binary ? "_trigger.bin" : "_trigger.csv");
            if (hasXZero && binary) files["xzero"] = Path.GetFileName(basePath) + "_xzero.bin";

            var meta = new Dictionary<string, object>();
            meta["format_version"] = 1;
            meta["program"] = "FAST_Scan Time Resolution";
            meta["source"] = sourceName;
            meta["storage"] = binary ? "binary" : "csv";
            meta["started_local"] = startedAt.ToString("o", CultureInfo.InvariantCulture);
            meta["completed"] = completed;
            meta["frames"] = FramesWritten;
            meta["blocks"] = blocks;
            meta["points_per_frame"] = pointsPerFrame;
            meta["sample_period_s"] = samplePeriodSeconds;
            meta["sample_rate_hz"] = samplePeriodSeconds > 0 ? 1.0 / samplePeriodSeconds : 0.0;
            meta["trigger_index_samples"] = triggerIndex;
            meta["files"] = files;
            if (settings.MaxFrames > 0) meta["frame_limit"] = settings.MaxFrames;

            if (binary)
            {
                meta["byte_order"] = "little";
                meta["frame_layout"] = "frames are stored one after another; each frame has points_per_frame consecutive samples";
                meta["signal"] = ChannelInfo(floatMode ? "float32" : "int8", yMultiplier, yOffset, yZero);
                if (hasTrigger)
                    meta["trigger_signal"] = ChannelInfo(floatMode ? "float32" : "int8", triggerYMultiplier, triggerYOffset, triggerYZero);
                if (hasXZero)
                    meta["xzero"] = new Dictionary<string, object> { { "dtype", "float64" }, { "unit", "s" }, { "per", "frame" } };
                string dtype = floatMode ? "<f4" : "i1";
                meta["python_example"] =
                    "import numpy as np, json; m = json.load(open('<base>.json')); " +
                    "raw = np.fromfile('<signal file>', dtype='" + dtype + "').reshape(-1, m['points_per_frame']); " +
                    "volts = m['signal']['y_zero'] + m['signal']['y_multiplier'] * (raw - m['signal']['y_offset'])";
            }
            else
            {
                meta["csv_columns"] = "frame" + (hasXZero ? ",xzero_s" : "") + ",v0..v(points_per_frame-1) (volts, 7 significant digits)";
                meta["python_example"] = "import pandas as pd; df = pd.read_csv('<signal file>')";
            }

            if (floatMode)
                meta["voltage_scale_note"] = "digitizer: nominal scale (12 bits over 1 Vpp, zero at code 2048); not a calibration";

            var settingsObject = new Dictionary<string, object>();
            foreach (KeyValuePair<string, object> item in context)
                settingsObject[item.Key] = item.Value;
            meta["settings"] = settingsObject;

            var json = new JsonSerializerSettings
            {
                Formatting = Formatting.Indented,
                ReferenceLoopHandling = ReferenceLoopHandling.Ignore
            };
            json.Converters.Add(new StringEnumConverter());

            string text;
            try
            {
                text = JsonConvert.SerializeObject(meta, json);
            }
            catch (JsonException)
            {
                // Configurações não serializáveis não podem impedir a gravação dos dados.
                meta["settings"] = "not serializable";
                text = JsonConvert.SerializeObject(meta, json);
            }
            File.WriteAllText(basePath + ".json", text, new UTF8Encoding(false));
        }

        private Dictionary<string, object> ChannelInfo(string dtype, double multiplier, double offset, double zero)
        {
            return new Dictionary<string, object>
            {
                { "dtype", dtype },
                { "y_multiplier", multiplier },
                { "y_offset", offset },
                { "y_zero", zero },
                { "volts_formula", "volts = y_zero + y_multiplier * (value - y_offset)" },
                { "saturation_high_code", saturationHighCode },
                { "saturation_low_code", saturationLowCode }
            };
        }

        // ------------------------------------------------------------------
        // Fim
        // ------------------------------------------------------------------
        public void Dispose()
        {
            if (disposed) return;
            disposed = true;

            Exception first = null;
            IDisposable[] resources = { signalBin, triggerBin, xzeroBin, signalCsv, triggerCsv };
            foreach (IDisposable resource in resources)
            {
                try { if (resource != null) resource.Dispose(); }
                catch (Exception ex) { if (first == null) first = ex; }
            }

            if (started)
            {
                try { WriteMetadata(true); }
                catch (Exception ex) { if (first == null) first = ex; }
            }

            if (first != null)
                throw new IOException("Error finishing the recording: " + first.Message, first);
        }
    }
}
