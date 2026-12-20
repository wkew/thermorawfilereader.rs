using System;
using System.IO;
using System.Runtime.InteropServices;

using ThermoFisher.CommonCore.Data.Business;
using ThermoFisher.CommonCore.Data.Interfaces;
using ThermoFisher.CommonCore.RawFileReader;
using ThermoFisher.CommonCore.Data.FilterEnums;
using ThermoFisher.CommonCore.RandomAccessReaderPlugin;

using Google.FlatBuffers;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Linq;
using System.Text;
using System.Buffers.Binary;
using System.ComponentModel;

namespace librawfilereader
{

    public struct IsolationWindow
    {
        public double LowerMZ;
        public double TargetMZ;
        public double UpperMZ;

        public IsolationWindow(double isolationWidth, double monoisotopicMZ, double isolationOffset)
        {
            LowerMZ = monoisotopicMZ + isolationOffset - isolationWidth / 2;
            UpperMZ = monoisotopicMZ + isolationOffset + isolationWidth / 2;
            TargetMZ = monoisotopicMZ;
        }
    }

    public struct ActivationProperties
    {
        public DissociationMethod Dissociation;
        public double Energy;
        public bool IsSupplemental;

        public bool IsElectronDissociation => Dissociation == DissociationMethod.ECD || Dissociation == DissociationMethod.ETD;
        public bool IsCollisionalDissociation => Dissociation == DissociationMethod.HCD || Dissociation == DissociationMethod.CID;
    }

    public struct PrecursorProperties
    {
        public double MonoisotopicMZ;
        public int PrecursorCharge;
        public IsolationWindow IsolationWindow;
        public int MasterScanNumber;
        public List<ActivationProperties> Activation;
    }

    public struct AcquisitionProperties
    {
        public double InjectionTime;
        public List<double> CompensationVoltage = new List<double>();
        public MassAnalyzer Analyzer;
        public IonizationMode Ionization;
        public double LowMZ;
        public double HighMZ;
        public int ScanEventNumber;
        public float? Resolution;

        public static MassAnalyzer CastMassAnalyzer(MassAnalyzerType analyzer)
        {
            switch (analyzer)
            {
                case MassAnalyzerType.MassAnalyzerASTMS:
                    {
                        return MassAnalyzer.ASTMS;
                    }
                case MassAnalyzerType.MassAnalyzerFTMS:
                    {
                        return MassAnalyzer.FTMS;
                    }
                case MassAnalyzerType.MassAnalyzerTOFMS:
                    {
                        return MassAnalyzer.TOFMS;
                    }
                case MassAnalyzerType.MassAnalyzerITMS:
                    {
                        return MassAnalyzer.ITMS;
                    }
                case MassAnalyzerType.MassAnalyzerSQMS:
                    {
                        return MassAnalyzer.SQMS;
                    }
                case MassAnalyzerType.MassAnalyzerSector:
                    {
                        return MassAnalyzer.Sector;
                    }
                case MassAnalyzerType.Any:
                    {
                        return MassAnalyzer.Unknown;
                    }
                default:
                    {
                        return MassAnalyzer.Unknown;
                    }
            };
        }
        public static IonizationMode CastIonizationMode(IonizationModeType ionizationModeType)
        {
            int value = (int)ionizationModeType;
            return (IonizationMode)value;
        }

        public AcquisitionProperties(double injectionTime, List<double> compensationVoltage, MassAnalyzerType analyzer, double lowMZ, double highMZ, int scanEventNumber, float? resolution)
        {
            InjectionTime = injectionTime;
            CompensationVoltage = compensationVoltage ?? new List<double>();
            Analyzer = CastMassAnalyzer(analyzer);
            LowMZ = lowMZ;
            HighMZ = highMZ;
            ScanEventNumber = scanEventNumber;
            Resolution = resolution;
        }
    }

    /// <summary>
    /// The buffers <c>Exports.AverageSpectra</c> fills, laid out as the Rust caller's struct.
    /// </summary>
    [StructLayout(LayoutKind.Sequential)]
    public struct AverageOutputs
    {
        public RawVec Spectrum;
        public RawVec Centroids;
        public RawVec Extended;
        public int ScansCombined;
    }

    [StructLayout(LayoutKind.Sequential)]
    public unsafe struct RawVec
    {
        public byte* Data;
        public nuint Len;
        public nuint Capacity;

        public Span<byte> AsSpan()
        {
            return new Span<byte>(Data, (int)Len);
        }

        public Span<byte> AsSpanOffset(int offset)
        {
            return AsSpan().Slice(offset);
        }

        public override string ToString()
        {
            return $"RawVec({(long)Data:X}, {Len}/{Capacity})";
        }
    }

    /// <summary>
    /// A set of error codes to describe how creating and using a `RawFileReader` might fail (or not).
    ///
    /// This is FFI safe and mirrored by an equivalent enum on the other side.
    /// </summary>
    public enum RawFileReaderError : uint
    {
        Ok = 0,
        FileNotFound,
        InvalidFormat,
        HandleNotFound,

        Error = 999
    }

    /// <summary>
    /// Represent a reader for a Thermo RAW file that packages spectra and metadata
    /// into FlatBuffers for ease of exchange.
    /// </summary>
    public class RawFileReader : IDisposable
    {
        /// <summary>
        /// The path to read the RAW file from.
        /// </summary>
        public string Path;
        /// <summary>
        /// A mapping to look up the nearest previous spectrum of a given
        /// MS level
        /// </summary>
        Dictionary<int, List<int?>> PreviousMSLevels;
        Dictionary<short, uint> MSLevelCounts;

        /// <summary>
        /// An index look up mapping trailer keys by index that lets us avoid
        /// looping over all trailer entries
        /// </summary>
        Dictionary<string, int> TrailerMap;
        HeaderItem[] Headers;

        /// <summary>
        /// The actual Thermo-provided reader implementation
        /// </summary>
        // public IRawDataPlus Handle;
        public IRawFileThreadManager Manager;

        /// <summary>
        /// The status of the reader, determined when the file is first opened
        /// </summary>
        public RawFileReaderError Status;
        /// <summary>
        /// A static look up of instrument configurations to a unique identifier
        /// </summary>
        public Dictionary<(MassAnalyzer, IonizationMode), long> InstrumentConfigsByComponents;

        /// <summary>
        /// Whether or not to include the actual mass spectrum data in the message buffers.
        /// This is useful to disable if you just want to scoop up metadata.
        /// </summary>
        public bool IncludeSignal = true;

        /// <summary>
        /// Whether or not to pick peaks, simplifying profile spectra if they are not already stored
        /// as centroid peaks. Defaults to `false`.
        /// </summary>
        public bool CentroidSpectra = false;

        public RawFileReader(string path)
        {
            Path = path;
            Manager = RawFileReaderAdapter.RandomAccessThreadedFileFactory(Path, RandomAccessFileManager.Instance);
            Status = RawFileReaderError.Ok;
            InstrumentConfigsByComponents = new();
            PreviousMSLevels = new();
            TrailerMap = new();
            MSLevelCounts = new();
            try
            {
                Status = Configure();
            }
            catch
            {
                Dispose();
                throw;
            }
        }

        IRawDataPlus GetHandleRaw()
        {
            var accessor = Manager.CreateThreadAccessor();
            return accessor;
        }

        IRawDataPlus GetHandle()
        {
            var accessor = GetHandleRaw();
            accessor.SelectInstrument(Device.MS, 1);
            accessor.IncludeReferenceAndExceptionData = true;
            return accessor;
        }

        public string FileErrorMessage() {
            var accessor = GetHandleRaw();
            string buffer = "";
            if (accessor.IsError) {
                if (accessor.FileError.HasError) {
                    buffer += accessor.FileError.ErrorMessage + "\n";
                }
                if (accessor.FileError.HasWarning) {
                    buffer += accessor.FileError.WarningMessage + "\n";
                }
            }
            return buffer;
        }

        public int FirstSpectrum()
        {
            return GetHandle().RunHeaderEx.FirstSpectrum;
        }

        public int LastSpectrum()
        {
            return GetHandle().RunHeaderEx.LastSpectrum;
        }

        public int SpectrumCount()
        {
            return GetHandle().RunHeaderEx.SpectraCount;
        }

        public void Dispose()
        {
            try { System.Threading.Interlocked.Exchange(ref Manager, null)?.Dispose(); }
            catch (Exception error)
            {
                try { Console.Error.WriteLine(error); }
                catch (Exception) { /* Diagnostics must not escape Close. */ }
            }
        }

        /// <summary>
        /// A static lookup to convert Thermo's MSOrderType enum to an MS level integer
        /// </summary>
        private static Dictionary<MSOrderType, short> MSLevelMap = new Dictionary<MSOrderType, short>() {
            {MSOrderType.Ms, 1},
            {MSOrderType.Ms2, 2},
            {MSOrderType.Ms3, 3},
            {MSOrderType.Ms4, 4},
            {MSOrderType.Ms5, 5},
            {MSOrderType.Ms6, 6},
            {MSOrderType.Ms7, 7},
            {MSOrderType.Ms8, 8},
            {MSOrderType.Ms9, 9},
            {MSOrderType.Ms10, 10},
            {MSOrderType.Ng, 2},
            {MSOrderType.Nl, 2},
            {MSOrderType.Par, 2},
        };

        /// <summary>
        /// Get the MS level of the scan as an integer
        /// </summary>
        /// <param name="filter">The scan filter for a given scan which holds much of the metadata</param>
        /// <returns>The MS level of the scan</returns>
        short MSLevelFromFilter(IScanFilter filter)
        {
            short msLevel;
            if (MSLevelMap.TryGetValue(filter.MSOrder, out msLevel))
            {
                return msLevel;
            }
            return 1;
        }

        /// <summary>
        /// Find the scan number of the precursor, which is assumed to be the most recent spectrum of a lower
        /// MS level, if it was not indicated some other way. This method is used when the Master Scan Number was
        /// not set in a trailer value.
        /// </summary>
        /// <param name="scanNumber">The scan number to search back from</param>
        /// <param name="msLevel">The MS level to search for lesser values from</param>
        /// <param name="accessor">The current RAW file accessor</param>
        /// <returns>The scan number of the most recent lower MS level spectrum</returns>
        int FindPreviousPrecursor(int scanNumber, short msLevel, IRawDataPlus accessor)
        {
            int i = scanNumber - 1;
            while (i > 0)
            {
                var filter = accessor.GetFilterForScanNumber(i);
                var levelOf = MSLevelFromFilter(filter);
                if (levelOf < msLevel)
                {
                    return i;
                }
                else
                {
                    i -= 1;
                }
            }
            return i;
        }

        private static Dictionary<ActivationType, DissociationMethod> DissociationMethodMap = new Dictionary<ActivationType, DissociationMethod>() {
            {ActivationType.CollisionInducedDissociation, DissociationMethod.CID},
            {ActivationType.ElectronCaptureDissociation, DissociationMethod.ECD},
            {ActivationType.ElectronTransferDissociation, DissociationMethod.ETD},
            {ActivationType.HigherEnergyCollisionalDissociation, DissociationMethod.HCD},
            {ActivationType.NegativeElectronTransferDissociation, DissociationMethod.NETD},
            {ActivationType.MultiPhotonDissociation, DissociationMethod.MPD},
            {ActivationType.ProtonTransferReaction, DissociationMethod.PTD},
        };

        ActivationProperties HandleReaction(IReaction reaction)
        {
            var act = new ActivationProperties {
                Dissociation = DissociationMethod.Unknown,
                Energy = reaction.CollisionEnergy,
                IsSupplemental = false
            };
            DissociationMethodMap.TryGetValue(reaction.ActivationType, out act.Dissociation);
            return act;
        }

        List<(short, List<IReaction>, double?)> ProcessReactions(short msLevel, IScanFilter filter)
        {
            var n = filter.MassCount;
            short block = 0;
            List<IReaction> chunk = [];
            List<(short, List<IReaction>, double?)> result = [];
            for(var i = n - 1; i >= 0; i--)
            {
                var reaction = filter.GetReaction(i);
                chunk.Add(reaction);
                if (!reaction.MultipleActivation)
                {
                    result.Add((block, chunk, chunk.Select<IReaction, double?>(r => r.IsolationWidth).FirstOrDefault(v => v > 0)));
                    chunk = [];
                    block += 1;
                }
            }
            if (chunk.Count > 0) result.Add((block, chunk, chunk.Select<IReaction, double?>(r => r.IsolationWidth).FirstOrDefault(v => v > 0)));
            double? lastWidth = null;
            List<(short, List<IReaction>, double?)> tmp = new(result.Count);
            for(var i = result.Count - 1; i >= 0; i--)
            {
                var triple = result[i];
                if (triple.Item3 != null)
                {
                    lastWidth = triple.Item3;
                    tmp.Add(triple);
                }
                else
                {
                    tmp.Add((triple.Item1, triple.Item2, lastWidth));
                }
            }
            return tmp;
        }

        List<ActivationProperties> ConvertActivations(List<IReaction> reactions)
        {
            List<ActivationProperties> activations = reactions.Select(HandleReaction).ToList();
            if (activations.Count == 2)
            {
                if (activations[0].IsCollisionalDissociation && activations[1].IsElectronDissociation)
                    activations.Reverse();
                if (activations[0].IsElectronDissociation && activations[1].IsCollisionalDissociation)
                {
                    var x = activations[1];
                    x.IsSupplemental = true;
                    activations[1] = x;
                }
            }
            return activations;
        }

        private const string InjectionTimeKey = "Ion Injection Time (ms)";
        private const string ScanEventKey = "Scan Event";
        private const string MasterScanKey = "Master Scan Number";
        private const string MonoisotopicMZKey = "Monoisotopic M/Z";
        private const string ChargeStateKey = "Charge State";
        private static readonly string[] IsolationLevelKeys = [
            "MS2 Isolation Width",
            "MS3 Isolation Width",
            "MS4 Isolation Width",
            "MS5 Isolation Width",
            "MS6 Isolation Width",
            "MS7 Isolation Width",
            "MS8 Isolation Width",
            "MS9 Isolation Width",
            "MS10 Isolation Width"
        ];

        private static readonly string OrbitrapResolutionKey = "Orbitrap Resolution";
        private static readonly string FTResolutionKey = "FT Resolution";

        bool GetShortTrailerExtraFor(IRawDataPlus accessor, int scanNumber, string key, out short value)
        {
            object tmp;
            HeaderItem header;
            int headerIdx;

            if (TrailerMap.TryGetValue(key, out headerIdx))
            {
                tmp = accessor.GetTrailerExtraValue(scanNumber, headerIdx);
                header = Headers[headerIdx];
                if (tmp != null)
                {
                    try {
                        switch (header.DataType)
                        {
                            case GenericDataTypes.SHORT:
                                {
                                    value = (short)tmp;
                                    return true;
                                }
                            case GenericDataTypes.LONG:
                                {
                                    value = Convert.ToInt16(tmp);
                                    return true;
                                }
                            case GenericDataTypes.ULONG:
                                {
                                    value = Convert.ToInt16(tmp);
                                    return true;
                                }
                            case GenericDataTypes.USHORT:
                                {
                                    value = (short)(ushort)tmp;
                                    return true;
                                }
                            default:
                                {
                                    value = Convert.ToInt16(tmp);
                                    return true;
                                }
                        }
                    } catch (InvalidCastException) {
                        value = Convert.ToInt16(tmp);
                        return true;
                    }

                }
            }
            value = 0;
            return false;
        }

        bool GetIntTrailerExtraFor(IRawDataPlus accessor, int scanNumber, string key, out int value, int defaultValue=0)
        {
            object tmp;
            HeaderItem header;
            int headerIdx;

            if (TrailerMap.TryGetValue(key, out headerIdx))
            {
                tmp = accessor.GetTrailerExtraValue(scanNumber, headerIdx);
                header = Headers[headerIdx];
                if (tmp != null)
                {
                    try {
                        switch (header.DataType)
                        {
                            case GenericDataTypes.SHORT:
                                {
                                    value = (short)tmp;
                                    return true;
                                }
                            case GenericDataTypes.LONG:
                                {
                                    value = (int)(long)tmp;
                                    return true;
                                }
                            case GenericDataTypes.ULONG:
                                {
                                    value = (int)(ulong)tmp;
                                    return true;
                                }
                            case GenericDataTypes.USHORT:
                                {
                                    value = (ushort)tmp;
                                    return true;
                                }
                            default:
                                {
                                    value = Convert.ToInt32(tmp);
                                    return true;
                                }
                        }
                    }
                    catch (InvalidCastException) {
                        value = Convert.ToInt32(tmp);
                        return true;
                    }
                }
            }
            value = defaultValue;
            return false;
        }

        bool GetDoubleTrailerExtraFor(IRawDataPlus accessor, int scanNumber, string key, out double value) {
            object tmp;
            HeaderItem header;
            int headerIdx;

            if (TrailerMap.TryGetValue(key, out headerIdx))
            {
                tmp = accessor.GetTrailerExtraValue(scanNumber, headerIdx);
                header = Headers[headerIdx];
                if (tmp != null)
                {
                    try {
                        switch (header.DataType)
                        {
                            case GenericDataTypes.FLOAT:
                                {
                                    value = (float)tmp;
                                    return true;
                                }
                            case GenericDataTypes.DOUBLE:
                                {
                                    value = (double)tmp;
                                    return true;
                                };
                            default:
                                {
                                    value = Convert.ToDouble(tmp);
                                    return true;
                                }
                        }
                    } catch (InvalidCastException) {
                        value = Convert.ToDouble(tmp);
                        return true;
                    }
                }
            }
            value = 0;
            return false;
        }

        (List<PrecursorProperties>, AcquisitionProperties) ExtractPrecursorAndTrailerMetadata(
                int scanNumber, short msLevel, IScanFilter filter, IRawDataPlus accessor, ScanStatistics stats)
        {
            var trailers = accessor.GetTrailerExtraInformation(scanNumber);

            var n = trailers.Length;
            double monoisotopicMZ = 0.0;
            short precursorCharge = 0;
            double isolationWidth = 0.0;
            double injectionTime = 0.0;
            int masterScanNumber = -1;
            short scanEventNum = 1;
            double resolution = 0.0;
            float? resolution_opt = null;

            GetDoubleTrailerExtraFor(accessor, scanNumber, InjectionTimeKey, out injectionTime);
            GetShortTrailerExtraFor(accessor, scanNumber, ScanEventKey, out scanEventNum);

            if (msLevel > 1)
            {
                GetIntTrailerExtraFor(accessor, scanNumber, MasterScanKey, out masterScanNumber, -1);
                if (masterScanNumber > 0) {
                    masterScanNumber -= 1;
                };
                GetDoubleTrailerExtraFor(accessor, scanNumber, MonoisotopicMZKey, out monoisotopicMZ);
                GetShortTrailerExtraFor(accessor, scanNumber, ChargeStateKey, out precursorCharge);
            }

            if (!GetDoubleTrailerExtraFor(accessor, scanNumber, OrbitrapResolutionKey, out resolution)) {
                GetDoubleTrailerExtraFor(accessor, scanNumber, FTResolutionKey, out resolution);
            };
            resolution_opt = resolution <= 0.0 ? null : (float)resolution;

            AcquisitionProperties acquisitionProperties = new AcquisitionProperties(
                injectionTime, new List<double>(), filter.MassAnalyzer, stats.LowMass, stats.HighMass, scanEventNum, resolution_opt);

            if (filter.CompensationVoltage == TriState.On)
            {
                for (int i = 0; i < filter.CompensationVoltageCount; i++)
                {
                    acquisitionProperties.CompensationVoltage.Add(filter.CompensationVoltageValue(i));
                }
            }

            if (msLevel > 1)
            {
                var reactions = ProcessReactions(msLevel, filter);
                var reactionStack = new Stack<(short, List<IReaction>, double?)>(reactions);
                var msLevelProbe = msLevel;
                List<ActivationProperties> activation;
                List<PrecursorProperties> precursorProps = [];
                while (msLevelProbe > 1)
                {
                    if (monoisotopicMZ == 0.0)
                    {
                        monoisotopicMZ = filter.GetMass(msLevelProbe - 2);
                    }

                    if (masterScanNumber == -1)
                    {
                        masterScanNumber = FindPreviousPrecursor(scanNumber, msLevelProbe, accessor);
                        if (masterScanNumber > 0) masterScanNumber--;
                    }
                    GetDoubleTrailerExtraFor(accessor, scanNumber, IsolationLevelKeys[msLevelProbe - 2], out isolationWidth);

                    var (_, reactionsOf, isolationWidthOf) = reactionStack.Pop();
                    activation = ConvertActivations(reactionsOf);
                    IReaction r = reactionsOf.FirstOrDefault(r => r.IsolationWidth > 0);
                    IsolationWindow window = new IsolationWindow(
                        double.Max(isolationWidthOf ?? 0, isolationWidth),
                        r != null ? r.PrecursorMass : filter.GetMass(msLevelProbe - 2),
                        r?.IsolationWidthOffset ?? 0
                    );
                    PrecursorProperties props = new PrecursorProperties
                    {
                        PrecursorCharge = precursorCharge,
                        MasterScanNumber = masterScanNumber,
                        MonoisotopicMZ = monoisotopicMZ,
                        IsolationWindow = window,
                        Activation = activation
                    };
                    precursorProps.Add(props);
                    msLevelProbe--;
                    monoisotopicMZ = 0.0;
                    if (masterScanNumber != -1)
                    {
                        GetIntTrailerExtraFor(accessor, masterScanNumber + 1, MasterScanKey, out masterScanNumber, -1);
                        if (masterScanNumber > 0) masterScanNumber -= 1;
                    }
                }

                return (precursorProps, acquisitionProperties);
            }
            else
            {
                return ([], acquisitionProperties);
            }
        }

        Offset<SpectrumData> StoreSpectrumData(int scanNumber, ScanStatistics stats, FlatBufferBuilder bufferBuilder, IRawDataPlus accessor, bool centroidSpectra)
        {
            // We have to write arrays in reverse order because FlatBuffers writes entries back-to-front.
            // By writing them in reverse here, we can read them out in the expected order on the other side
            // in Rust.
            Offset<SpectrumData> offset;
            if (centroidSpectra && !stats.IsCentroidScan)
            {
                var stream = accessor.GetCentroidStream(scanNumber, true);
                var centroids = stream.GetCentroids();

                SpectrumData.StartMzVector(bufferBuilder, centroids.Count);
                foreach (var val in centroids.Reverse())
                {
                    bufferBuilder.AddDouble(val.Mass);
                }
                var mzOffset = bufferBuilder.EndVector();

                SpectrumData.StartIntensityVector(bufferBuilder, centroids.Count);
                foreach (var val in centroids.Reverse())
                {
                    bufferBuilder.AddFloat((float)val.Intensity);
                }
                var intensityOffset = bufferBuilder.EndVector();

                offset = SpectrumData.CreateSpectrumData(bufferBuilder, mzOffset, intensityOffset);
            }
            else
            {
                var segScan = accessor.GetSegmentedScanFromScanNumber(scanNumber, null);

                SpectrumData.StartMzVector(bufferBuilder, segScan.PositionCount);
                foreach (var val in segScan.Positions.Reverse())
                {
                    bufferBuilder.AddDouble(val);
                }
                var mzOffset = bufferBuilder.EndVector();

                SpectrumData.StartIntensityVector(bufferBuilder, segScan.PositionCount);
                foreach (var val in segScan.Intensities.Reverse())
                {
                    bufferBuilder.AddFloat((float)val);
                }
                var intensityOffset = bufferBuilder.EndVector();
                offset = SpectrumData.CreateSpectrumData(bufferBuilder, mzOffset, intensityOffset);
            }
            return offset;
        }

        Dictionary<(MassAnalyzer, IonizationMode), long> FindAllMassAnalyzers()
        {
            var analyzers = new Dictionary<(MassAnalyzer, IonizationMode), long>();
            var accessor = GetHandle();
            var events = accessor.ScanEvents;

            int counter = 0;
            for (var segmentIdx = 0; segmentIdx < events.Segments; segmentIdx++) {
                for(var eventIdx = 0; eventIdx < events.GetEventCount(segmentIdx); eventIdx++) {
                    var ev = events.GetEvent(segmentIdx, eventIdx);
                    var a = AcquisitionProperties.CastMassAnalyzer(ev.MassAnalyzer);
                    var i = AcquisitionProperties.CastIonizationMode(ev.IonizationMode);
                    if (analyzers.ContainsKey((a, i)))
                    {
                        continue;
                    }
                    analyzers.Add((a, i), counter);
                    counter += 1;
                }
            }
            return analyzers;
        }

        public ByteBuffer GetInstrumentInfo()
        {
            var accessor = GetHandle();
            var instrument = accessor.GetInstrumentData();

            FlatBufferBuilder builder = new FlatBufferBuilder(128);
            var name = builder.CreateString(instrument.Name);
            var version = builder.CreateString(instrument.HardwareVersion);
            var model = builder.CreateString(instrument.Model);
            var serialNumber = builder.CreateString(instrument.SerialNumber);
            var softwareVersion = builder.CreateString(instrument.SoftwareVersion);

            var n = InstrumentConfigsByComponents.Count;
            InstrumentModelT.StartConfigurationsVector(builder, n);
            foreach (var ((analyzer, ionizer), i) in InstrumentConfigsByComponents)
            {
                var conf = InstrumentConfigurationT.CreateInstrumentConfigurationT(builder, analyzer, ionizer);
            }
            var confOffsets = builder.EndVector();
            InstrumentModelT.StartInstrumentModelT(builder);
            InstrumentModelT.AddConfigurations(builder, confOffsets);
            InstrumentModelT.AddHardwareVersion(builder, version);
            InstrumentModelT.AddName(builder, name);
            InstrumentModelT.AddModel(builder, model);
            InstrumentModelT.AddSerialNumber(builder, serialNumber);
            InstrumentModelT.AddSoftwareVersion(builder, softwareVersion);
            var off = InstrumentModelT.EndInstrumentModelT(builder);
            builder.Finish(off.Value);
            return builder.DataBuffer;
        }

        public uint GetInstrumentMethodCount()  {
            var accessor = GetHandle();
            return (uint)accessor.InstrumentMethodsCount;
        }

        public ByteBuffer GetInstrumentMethodFor(int method) {
            var accessor = GetHandle();
            string methodText = accessor.GetInstrumentMethod(method);

            string[] displayNames = accessor.GetAllInstrumentFriendlyNamesFromInstrumentMethod();
            string[] names = accessor.GetAllInstrumentNamesFromInstrumentMethod();

            var builder = new FlatBufferBuilder(4096);
            var textOffset = builder.CreateString(methodText);
            StringOffset nameOffset = new();
            StringOffset displayNameOffset = new();
            if (method < names.Length) {
                nameOffset = builder.CreateString(names[method]);
                displayNameOffset = builder.CreateString(displayNames[method]);
            }

            InstrumentMethodT.StartInstrumentMethodT(builder);
            InstrumentMethodT.AddIndex(builder, (byte)method);
            InstrumentMethodT.AddText(builder, textOffset);
            if (method < names.Length) {
                InstrumentMethodT.AddName(builder, nameOffset);
                InstrumentMethodT.AddDisplayName(builder, displayNameOffset);
            }

            var description = InstrumentMethodT.EndInstrumentMethodT(builder);
            builder.Finish(description.Value);
            return builder.DataBuffer;
        }

        public Offset<ChromatogramData> StoreChromatogramData(ChromatogramSignal signal, FlatBufferBuilder bufferBuilder) {
            ChromatogramData.StartTimeVector(bufferBuilder, signal.Times.Count);
            foreach(var t in signal.Times.Reverse()) {
                bufferBuilder.AddDouble(t);
            }
            var timeOffset = bufferBuilder.EndVector();

            ChromatogramData.StartIntensityVector(bufferBuilder, signal.Times.Count);
            foreach (var i in signal.Intensities.Reverse()) {
                bufferBuilder.AddFloat((float)i);
            }
            var intensityOffset = bufferBuilder.EndVector();

            ChromatogramData.StartChromatogramData(bufferBuilder);
            ChromatogramData.AddTime(bufferBuilder, timeOffset);
            ChromatogramData.AddIntensity(bufferBuilder, intensityOffset);
            var offset = ChromatogramData.EndChromatogramData(bufferBuilder);
            return offset;
        }

        public unsafe uint GetAdvancedPacketDataIndirect(
            int scanNumber,
            RawVec* noiseOut,
            RawVec* baselineOut,
            RawVec* massOut,
            RawVec* chargeOut,
            RawVec* resolutionOut
        )
        {
            var accessor = GetHandle();
            var packetData = accessor.GetAdvancedPacketData(scanNumber);
            var peakData = packetData.CentroidData;

            uint n = (uint)peakData.Length;

            if (peakData.Noises != null && peakData.Noises.Length > 0)
            {
                var noiseArr = Exports.AllocateRawVec(n * sizeof(float));
                var noiseSpan = noiseArr.AsSpan();
                for(var i = 0; i < peakData.Length; i++)
                {
                    BinaryPrimitives.WriteSingleLittleEndian(noiseSpan.Slice(i * 4), (float)peakData.Noises[i]);
                }
                *noiseOut = noiseArr;
            } else { noiseOut->Data = null; }
            if (peakData.Baselines != null && peakData.Baselines.Length > 0)
            {
                var baselineArr = Exports.AllocateRawVec(n * sizeof(float));
                var baselineSpan = baselineArr.AsSpan();
                for (var i = 0; i < peakData.Length; i++)
                {
                    BinaryPrimitives.WriteSingleLittleEndian(baselineSpan.Slice(i * 4), (float)peakData.Baselines[i]);
                }
                *baselineOut = baselineArr;
            } else { baselineOut->Data = null; }
            if (peakData.Masses != null && peakData.Masses.Length > 0)
            {
                var massArr = Exports.AllocateRawVec(n * sizeof(double));
                var massSpan = massArr.AsSpan();
                for (var i = 0; i < peakData.Length; i++)
                {
                    BinaryPrimitives.WriteDoubleLittleEndian(massSpan.Slice(i * 8), peakData.Masses[i]);
                }
                *massOut = massArr;
            } else { massOut->Data = null; }
            if (peakData.Charges != null && peakData.Charges.Length > 0)
            {
                var chargeArr = Exports.AllocateRawVec(n * sizeof(float));
                var chargeSpan = chargeArr.AsSpan();
                for (var i = 0; i < peakData.Length; i++)
                {
                    BinaryPrimitives.WriteSingleLittleEndian(chargeSpan.Slice(i * 4), (float)peakData.Charges[i]);
                }
                *chargeOut = chargeArr;
            }
            else { chargeOut->Data = null; }
            if (peakData.Resolutions != null && peakData.Resolutions.Length > 0)
            {
                var resolutionArr = Exports.AllocateRawVec(n * sizeof(float));
                var resolutionSpan = resolutionArr.AsSpan();
                for (var i = 0; i < peakData.Length; i++)
                {
                    BinaryPrimitives.WriteSingleLittleEndian(resolutionSpan.Slice(i * 4), (float)peakData.Resolutions[i]);
                }
                *resolutionOut = resolutionArr;
            }
            else { resolutionOut->Data = null; }
            return n;
        }

        public ByteBuffer GetAdvancedPacketData(int scanNumber, bool includeSampledNoise=true) {
            var accessor = GetHandle();
            var packetData = accessor.GetAdvancedPacketData(scanNumber);
            var peakData = packetData.CentroidData;

            FlatBufferBuilder builder = new FlatBufferBuilder(1024);

            VectorOffset? noiseOffset = null;
            VectorOffset? baselineOffset = null;
            VectorOffset? massOffset = null;
            VectorOffset? chargeOffset = null;
            VectorOffset? resolutionsOffset = null;

            if (peakData.Noises != null) {
                ExtendedSpectrumDataT.StartNoiseVector(builder, peakData.Noises.Length);
                foreach (var b in peakData.Noises.Reverse())
                {
                    builder.AddFloat((float)b);
                }
                noiseOffset = builder.EndVector();
            }

            if (peakData.Baselines != null)
            {
                ExtendedSpectrumDataT.StartBaselineVector(builder, peakData.Baselines.Length);
                foreach (var b in peakData.Baselines.Reverse())
                {
                    builder.AddFloat((float)b);
                }
                baselineOffset = builder.EndVector();
            }

            if (peakData.Masses != null) {
                ExtendedSpectrumDataT.StartMassVector(builder, peakData.Masses.Length);
                foreach (var b in peakData.Masses.Reverse())
                {
                    builder.AddDouble(b);
                }
                massOffset = builder.EndVector();
            }

            if (peakData.Charges != null) {
                ExtendedSpectrumDataT.StartChargeVector(builder, peakData.Charges.Length);
                foreach (var b in peakData.Charges.Reverse()) {
                    builder.AddFloat((float)b);
                }
                chargeOffset = builder.EndVector();
            }


            if (peakData.Resolutions != null)  {
                ExtendedSpectrumDataT.StartResolutionVector(builder, peakData.Resolutions.Length);
                foreach (var b in peakData.Resolutions.Reverse())
                {
                    builder.AddFloat((float)b);
                }
                resolutionsOffset = builder.EndVector();
            }

            VectorOffset? flagsOffset = null;
            if (peakData.Flags != null) {
                flagsOffset = ExtendedSpectrumDataT.CreateFlagsVector(builder, Array.ConvertAll(peakData.Flags, flag => (byte)flag));
            }

            VectorOffset? noiseBaselineOffset = null;
            VectorOffset? noiseMzOffset = null;
            VectorOffset? sampledNoiseOffset = null;
            if (includeSampledNoise) {
                var noiseData = packetData.NoiseData;
                ExtendedSpectrumDataT.StartSampledNoiseBaselineVector(builder, noiseData.Length);
                foreach (var b in noiseData.Reverse()) {
                    builder.AddFloat(b.Baseline);
                }
                noiseBaselineOffset = builder.EndVector();

                ExtendedSpectrumDataT.StartSampledNoiseMzVector(builder, noiseData.Length);
                foreach (var b in noiseData.Reverse())
                {
                    builder.AddFloat(b.Mass);
                }
                noiseMzOffset = builder.EndVector();

                ExtendedSpectrumDataT.StartSampledNoiseVector(builder, noiseData.Length);
                foreach (var b in noiseData.Reverse())
                {
                    builder.AddFloat(b.Noise);
                }
                sampledNoiseOffset = builder.EndVector();
            }

            ExtendedSpectrumDataT.StartExtendedSpectrumDataT(builder);
            if (noiseOffset.HasValue) ExtendedSpectrumDataT.AddNoise(builder, noiseOffset.Value);
            if (baselineOffset.HasValue) ExtendedSpectrumDataT.AddBaseline(builder, baselineOffset.Value);
            if (massOffset.HasValue) ExtendedSpectrumDataT.AddMass(builder, massOffset.Value);
            if (chargeOffset.HasValue) ExtendedSpectrumDataT.AddCharge(builder, chargeOffset.Value);
            if (resolutionsOffset.HasValue) ExtendedSpectrumDataT.AddResolution(builder, resolutionsOffset.Value);
            if (flagsOffset.HasValue) ExtendedSpectrumDataT.AddFlags(builder, flagsOffset.Value);

            if (includeSampledNoise) {
                if (noiseBaselineOffset.HasValue)
                    ExtendedSpectrumDataT.AddSampledNoiseBaseline(builder, noiseBaselineOffset.Value);
                if (noiseMzOffset.HasValue)
                    ExtendedSpectrumDataT.AddSampledNoiseMz(builder, noiseMzOffset.Value);
                if (sampledNoiseOffset.HasValue)
                    ExtendedSpectrumDataT.AddSampledNoise(builder, sampledNoiseOffset.Value);
            }

            var offset = ExtendedSpectrumDataT.EndExtendedSpectrumDataT(builder);
            builder.Finish(offset.Value);
            return builder.DataBuffer;
        }

        public ByteBuffer GetRawTrailersForScan(int scanNumber) {
            var accessor = GetHandle();
            var trailers = accessor.GetTrailerExtraInformation(scanNumber);

            FlatBufferBuilder builder = new FlatBufferBuilder(1024);

            var trailerOffsets = new Offset<TrailerValueT>[trailers.Length];

            for(var i = 0; i < trailers.Length; i++) {
                var label = trailers.Labels[i];
                var trimmed = label.TrimEnd(':');
                var labelOffset = builder.CreateString(trimmed);
                var valueOffset = builder.CreateString(trailers.Values[i]);
                var trailerOffset = TrailerValueT.CreateTrailerValueT(builder, labelOffset, valueOffset);
                trailerOffsets[i] = trailerOffset;
            }

            var trailersVecOffset = builder.CreateVectorOfTables(trailerOffsets);
            TrailerValuesT.StartTrailerValuesT(builder);
            TrailerValuesT.AddTrailers(builder, trailersVecOffset);
            var offset = TrailerValuesT.EndTrailerValuesT(builder);
            builder.Finish(offset.Value);
            return builder.DataBuffer;
        }

        public ByteBuffer GetSummaryTrace(TraceType traceType) {
            var accessor = GetHandle();
            var ticSettings = new ChromatogramTraceSettings(traceType);
            var tic = accessor.GetChromatogramDataEx([ticSettings], FirstSpectrum(), LastSpectrum());
            var signals = ChromatogramSignal.FromChromatogramData(tic);
            var signal = signals[0];

            var builder = new FlatBufferBuilder(4096);
            Offset<ChromatogramData> dataOffset = StoreChromatogramData(signal, builder);

            ChromatogramDescription.StartChromatogramDescription(builder);
            ChromatogramDescription.AddTraceType(builder, (TraceTypeT)(int)traceType);
            ChromatogramDescription.AddStartIndex(builder, FirstSpectrum());
            ChromatogramDescription.AddEndIndex(builder, LastSpectrum());
            ChromatogramDescription.AddData(builder, dataOffset);
            var description = ChromatogramDescription.EndChromatogramDescription(builder);
            builder.Finish(description.Value);
            return builder.DataBuffer;
        }

        static MassOptions ToMassOptions(double? tolerance, ToleranceUnitsT units)
        {
            if (!tolerance.HasValue) return null;
            if (!(tolerance.Value >= 0)) throw new ArgumentException($"Mass tolerance must be zero or positive, got {tolerance.Value}");
            var options = new MassOptions();
            options.Tolerance = tolerance.Value;
            options.ToleranceUnits = units switch
            {
                ToleranceUnitsT.Amu => ThermoFisher.CommonCore.Data.ToleranceUnits.amu,
                ToleranceUnitsT.Mmu => ThermoFisher.CommonCore.Data.ToleranceUnits.mmu,
                ToleranceUnitsT.Ppm => ThermoFisher.CommonCore.Data.ToleranceUnits.ppm,
                _ => throw new ArgumentException($"Unknown tolerance units {units}"),
            };
            return options;
        }

        static IScanFilter ParseFilter(IRawDataPlus accessor, string filter)
        {
            var parsed = accessor.GetFilterFromString(filter);
            if (parsed == null) throw new ArgumentException($"Invalid scan filter \"{filter}\"");
            return parsed;
        }

        (int, int) CheckScanRange(int startScan, int endScan)
        {
            int first = FirstSpectrum();
            int last = LastSpectrum();
            int start = startScan == 0 ? first : startScan;
            int end = endScan == 0 ? last : endScan;
            if (start < first || end > last || start > end)
                throw new ArgumentOutOfRangeException(nameof(startScan), $"Scan range {start}-{end} is not within {first}-{last}");
            return (start, end);
        }

        /// <summary>
        /// Build several chromatograms in one pass over the requested scans, with CommonCore's
        /// <c>GetChromatogramData</c>. Each trace has its own type, optional scan filter and mass ranges.
        /// </summary>
        public ByteBuffer GetChromatograms(ChromatogramRequestT request)
        {
            var accessor = GetHandle();
            accessor.IncludeReferenceAndExceptionData = request.IncludeReferencePeaks;
            var (start, end) = CheckScanRange(request.StartScan, request.EndScan);

            var settings = new IChromatogramSettings[request.TracesLength];
            for (var i = 0; i < settings.Length; i++)
            {
                var trace = request.Traces(i).Value;
                if (trace.TraceType < TraceTypeT.MassRange || trace.TraceType > TraceTypeT.PrecursorMass)
                    throw new ArgumentException($"Trace {i}: {trace.TraceType} is not a mass spectrometer trace");
                var traceSettings = new ChromatogramTraceSettings((TraceType)(int)trace.TraceType);
                if (trace.Filter != null)
                {
                    ParseFilter(accessor, trace.Filter);
                    traceSettings.Filter = trace.Filter;
                }
                if (trace.MassRangesLength > 0)
                {
                    var ranges = new ThermoFisher.CommonCore.Data.Business.Range[trace.MassRangesLength];
                    for (var j = 0; j < ranges.Length; j++)
                    {
                        var range = trace.MassRanges(j).Value;
                        if (!(range.Low <= range.High))
                            throw new ArgumentException($"Trace {i}: mass range {range.Low}-{range.High} is empty");
                        ranges[j] = new ThermoFisher.CommonCore.Data.Business.Range(range.Low, range.High);
                    }
                    traceSettings.MassRanges = ranges;
                }
                else if (trace.TraceType == TraceTypeT.MassRange)
                {
                    throw new ArgumentException($"Trace {i}: a MassRange trace needs at least one mass range");
                }
                settings[i] = traceSettings;
            }

            var options = ToMassOptions(request.Tolerance, request.ToleranceUnits);
            var data = options == null
                ? accessor.GetChromatogramData(settings, start, end)
                : accessor.GetChromatogramData(settings, start, end, options);
            var signals = settings.Length == 0 ? [] : ChromatogramSignal.FromChromatogramData(data);

            var builder = new FlatBufferBuilder(4096);
            var descriptions = new Offset<ChromatogramDescription>[signals.Length];
            for (var i = 0; i < signals.Length; i++)
            {
                var signal = signals[i];
                var timeOffset = ChromatogramData.CreateTimeVector(builder, signal.Times.ToArray());
                var intensityOffset = ChromatogramData.CreateIntensityVector(builder, signal.Intensities.Select(x => (float)x).ToArray());
                var scansOffset = ChromatogramData.CreateScansVector(builder, signal.Scans.ToArray());
                var dataOffset = ChromatogramData.CreateChromatogramData(builder, timeOffset, intensityOffset, scansOffset);
                descriptions[i] = ChromatogramDescription.CreateChromatogramDescription(
                    builder, request.Traces(i).Value.TraceType, dataOffset, start, end);
            }
            var chromatogramsOffset = ChromatogramCollectionT.CreateChromatogramsVector(builder, descriptions);
            var collection = ChromatogramCollectionT.CreateChromatogramCollectionT(builder, chromatogramsOffset);
            builder.Finish(collection.Value);
            return builder.DataBuffer;
        }

        /// <summary>The messages of an exception and its inner exceptions</summary>
        public static string DescribeError(Exception error)
        {
            var messages = new List<string>();
            for (var e = error; e != null; e = e.InnerException)
                messages.Add(e.Message.Length == 0 ? e.GetType().Name : e.Message);
            return string.Join(": ", messages);
        }

        public static ByteBuffer ErrorCollection(string message)
        {
            var builder = new FlatBufferBuilder(256);
            var errorOffset = builder.CreateString(message);
            var collection = ChromatogramCollectionT.CreateChromatogramCollectionT(builder, default, errorOffset);
            builder.Finish(collection.Value);
            return builder.DataBuffer;
        }

        /// <summary>
        /// Average scans with CommonCore's <c>AverageScans</c>, <c>AverageScansInScanRange</c> or
        /// <c>AverageScansInTimeRange</c>. Returns a <c>SpectrumDescription</c> message for the averaged
        /// scan and, when it has a centroid stream, a <c>SpectrumDescription</c> message of the centroids
        /// with an <c>ExtendedSpectrumDataT</c> message of their noise, baseline, charge and resolution,
        /// and their flags when the average is one stored scan.
        /// </summary>
        public (ByteBuffer, ByteBuffer, ByteBuffer, int) AverageSpectra(AverageRequestT request)
        {
            var accessor = GetHandle();
            accessor.IncludeReferenceAndExceptionData = request.IncludeReferencePeaks;
            var options = ToMassOptions(request.Tolerance, request.ToleranceUnits);
            Scan scan;
            IScanFilter filter;
            if (request.ScansLength > 0)
            {
                if (request.Filter != null || request.StartScan != 0 || request.EndScan != 0 || request.StartTime.HasValue || request.EndTime.HasValue)
                    throw new ArgumentException("A scan list cannot be combined with a filter, scan range or time range");
                int first = FirstSpectrum();
                int last = LastSpectrum();
                var scans = new List<int>(request.ScansLength);
                for (var i = 0; i < request.ScansLength; i++)
                {
                    var scanNumber = request.Scans(i);
                    if (scanNumber < first || scanNumber > last)
                        throw new ArgumentOutOfRangeException("scans", $"Scan {scanNumber} is not within {first}-{last}");
                    scans.Add(scanNumber);
                }
                filter = accessor.GetFilterForScanNumber(scans[0]);
                // CommonCore leaves the average of different kinds of scans undefined
                foreach (var scanNumber in scans)
                {
                    var other = accessor.GetFilterForScanNumber(scanNumber);
                    if (other.MSOrder != filter.MSOrder || other.MassAnalyzer != filter.MassAnalyzer
                        || other.Polarity != filter.Polarity || other.ScanData != filter.ScanData)
                        throw new ArgumentException($"Scan {scanNumber} ({other.ToString()}) is not the same kind of scan as scan {scans[0]} ({filter.ToString()})");
                }
                scan = ScanAverager(accessor).AverageScans(scans, options, false);
            }
            else if (request.StartTime.HasValue || request.EndTime.HasValue)
            {
                if (!request.StartTime.HasValue || !request.EndTime.HasValue)
                    throw new ArgumentException("A time range needs a start and an end time");
                var startTime = request.StartTime.Value;
                var endTime = request.EndTime.Value;
                if (!(startTime <= endTime))
                    throw new ArgumentOutOfRangeException("startTime", $"Time range {startTime}-{endTime} is empty");
                filter = request.Filter != null
                    ? ParseFilter(accessor, request.Filter)
                    : accessor.GetFilterForScanNumber(accessor.ScanNumberFromRetentionTime(startTime));
                scan = ScanAverager(accessor).AverageScansInTimeRange(startTime, endTime, filter, options);
            }
            else
            {
                var (start, end) = CheckScanRange(request.StartScan, request.EndScan);
                filter = request.Filter != null ? ParseFilter(accessor, request.Filter) : accessor.GetFilterForScanNumber(start);
                scan = ScanAverager(accessor).AverageScansInScanRange(start, end, filter, options);
            }
            if (scan == null)
                throw new InvalidOperationException("No scans matched the request");

            var segments = scan.SegmentedScan;
            var mode = scan.ScanStatistics.IsCentroidScan ? SpectrumMode.Centroid : SpectrumMode.Profile;
            var spectrum = AveragedDescription(scan, filter, segments.Positions, segments.Intensities, mode);
            ByteBuffer centroids = null;
            ByteBuffer extended = null;
            if (scan.HasCentroidStream)
            {
                var stream = scan.CentroidScan;
                centroids = AveragedDescription(scan, filter, stream.Masses, stream.Intensities, SpectrumMode.Centroid);
                // The averager returns every flag of a combined scan as 0, so flags are kept only
                // when CommonCore returns one stored scan as it is.
                extended = CentroidExtendedData(stream, scan.ScansCombined <= 1);
            }
            // CommonCore reports 0 when a single scan is returned as it is
            return (spectrum, centroids, extended, Math.Max(scan.ScansCombined, 1));
        }

        // CommonCore's Extensions.AverageScans* get this averager from ScanAveragerFactory, which
        // loads BackgroundSubtraction by path into the default load context. The shim runs in its
        // own load context, so the types do not match there; create it from the referenced
        // assembly instead. With no FtAverageOptions, the two are the same averager.
        static IScanAveragePlus ScanAverager(IRawDataPlus accessor) =>
            ThermoFisher.CommonCore.BackgroundSubtraction.ScanAveragerPlus.FromFile(accessor);

        ByteBuffer AveragedDescription(Scan scan, IScanFilter filter, double[] mz, double[] intensity, SpectrumMode mode)
        {
            mz ??= [];
            intensity ??= [];
            var builder = new FlatBufferBuilder(mz.Length * 12 + 1024);
            var mzOffset = SpectrumData.CreateMzVectorBlock(builder, mz);
            var intensityOffset = SpectrumData.CreateIntensityVectorBlock(builder, Array.ConvertAll(intensity, x => (float)x));
            var dataOffset = SpectrumData.CreateSpectrumData(builder, mzOffset, intensityOffset);
            var filterStringOffset = builder.CreateString(filter.ToString());

            SpectrumDescription.StartSpectrumDescription(builder);
            SpectrumDescription.AddData(builder, dataOffset);
            SpectrumDescription.AddIndex(builder, scan.ScanStatistics.ScanNumber - 1);
            SpectrumDescription.AddMsLevel(builder, (byte)MSLevelFromFilter(filter));
            SpectrumDescription.AddPolarity(builder, GetPolarity(filter));
            SpectrumDescription.AddMode(builder, mode);
            SpectrumDescription.AddTime(builder, scan.ScanStatistics.StartTime);
            SpectrumDescription.AddFilterString(builder, filterStringOffset);
            SpectrumDescription.AddMsOrder(builder, (MSOrder)filter.MSOrder);
            SpectrumDescription.AddScanMode(builder, (ScanMode)(byte)filter.ScanMode);
            var description = SpectrumDescription.EndSpectrumDescription(builder);
            builder.Finish(description.Value);
            return builder.DataBuffer;
        }

        static ByteBuffer CentroidExtendedData(CentroidStream stream, bool includeFlags)
        {
            var builder = new FlatBufferBuilder(stream.Length * 24 + 256);
            VectorOffset? Floats(double[] values, Func<FlatBufferBuilder, float[], VectorOffset> create) =>
                values == null ? null : create(builder, Array.ConvertAll(values, x => (float)x));
            var mass = stream.Masses == null ? (VectorOffset?)null : ExtendedSpectrumDataT.CreateMassVectorBlock(builder, stream.Masses);
            var noise = Floats(stream.Noises, ExtendedSpectrumDataT.CreateNoiseVectorBlock);
            var baseline = Floats(stream.Baselines, ExtendedSpectrumDataT.CreateBaselineVectorBlock);
            var charge = Floats(stream.Charges, ExtendedSpectrumDataT.CreateChargeVectorBlock);
            var resolution = Floats(stream.Resolutions, ExtendedSpectrumDataT.CreateResolutionVectorBlock);
            var flags = !includeFlags || stream.Flags == null ? (VectorOffset?)null : ExtendedSpectrumDataT.CreateFlagsVector(builder, Array.ConvertAll(stream.Flags, flag => (byte)flag));

            ExtendedSpectrumDataT.StartExtendedSpectrumDataT(builder);
            if (mass.HasValue) ExtendedSpectrumDataT.AddMass(builder, mass.Value);
            if (noise.HasValue) ExtendedSpectrumDataT.AddNoise(builder, noise.Value);
            if (baseline.HasValue) ExtendedSpectrumDataT.AddBaseline(builder, baseline.Value);
            if (charge.HasValue) ExtendedSpectrumDataT.AddCharge(builder, charge.Value);
            if (resolution.HasValue) ExtendedSpectrumDataT.AddResolution(builder, resolution.Value);
            if (flags.HasValue) ExtendedSpectrumDataT.AddFlags(builder, flags.Value);
            var offset = ExtendedSpectrumDataT.EndExtendedSpectrumDataT(builder);
            builder.Finish(offset.Value);
            return builder.DataBuffer;
        }

        static ByteBuffer LabelValuePairs(IList<string> labels, IList<string> values)
        {
            var builder = new FlatBufferBuilder(1024);
            var offsets = new Offset<TrailerValueT>[labels.Count];
            for (var i = 0; i < offsets.Length; i++)
            {
                var labelOffset = builder.CreateString(labels[i] ?? "");
                var valueOffset = builder.CreateString(values[i] ?? "");
                offsets[i] = TrailerValueT.CreateTrailerValueT(builder, labelOffset, valueOffset);
            }
            var vectorOffset = TrailerValuesT.CreateTrailersVector(builder, offsets);
            var offset = TrailerValuesT.CreateTrailerValuesT(builder, vectorOffset);
            builder.Finish(offset.Value);
            return builder.DataBuffer;
        }

        public int GetTuneDataCount() => GetHandle().GetTuneDataCount();

        /// <summary>
        /// The <c>index</c>-th tune data record as label/value pairs. Labels are as stored, so section
        /// headers and trailing colons are kept. Returns null for an index out of range.
        /// </summary>
        public ByteBuffer GetTuneData(int index)
        {
            var accessor = GetHandle();
            if (index < 0 || index >= accessor.GetTuneDataCount()) return null;
            var entry = accessor.GetTuneData(index);
            return LabelValuePairs(entry.Labels, entry.Values);
        }

        public ByteBuffer GetErrorLog()
        {
            var accessor = GetHandle();
            var count = accessor.RunHeaderEx.ErrorLogCount;
            var builder = new FlatBufferBuilder(1024);
            var offsets = new Offset<ErrorLogEntryT>[count];
            for (var i = 0; i < count; i++)
            {
                var item = accessor.GetErrorLogItem(i);
                var messageOffset = builder.CreateString(item.Message ?? "");
                offsets[i] = ErrorLogEntryT.CreateErrorLogEntryT(builder, item.RetentionTime, messageOffset);
            }
            var entriesOffset = ErrorLogT.CreateEntriesVector(builder, offsets);
            var offset = ErrorLogT.CreateErrorLogT(builder, entriesOffset);
            builder.Finish(offset.Value);
            return builder.DataBuffer;
        }

        /// <summary>
        /// Every <c>SampleInformation</c> field as label/value pairs, numbers in invariant culture
        /// and the user text columns as "UserText[i]".
        /// </summary>
        public ByteBuffer GetSampleInformation()
        {
            var info = GetHandle().SampleInformation;
            string Number(double value) => value.ToString(System.Globalization.CultureInfo.InvariantCulture);
            var pairs = new List<(string, string)>
            {
                ("SampleId", info.SampleId),
                ("SampleName", info.SampleName),
                ("Comment", info.Comment),
                ("Vial", info.Vial),
                ("SampleType", info.SampleType.ToString()),
                ("Barcode", info.Barcode),
                ("BarcodeStatus", info.BarcodeStatus.ToString()),
                ("CalibrationLevel", info.CalibrationLevel),
                ("CalibrationFile", info.CalibrationFile),
                ("InstrumentMethodFile", info.InstrumentMethodFile),
                ("ProcessingMethodFile", info.ProcessingMethodFile),
                ("RawFileName", info.RawFileName),
                ("Path", info.Path),
                ("RowNumber", info.RowNumber.ToString(System.Globalization.CultureInfo.InvariantCulture)),
                ("InjectionVolume", Number(info.InjectionVolume)),
                ("SampleVolume", Number(info.SampleVolume)),
                ("SampleWeight", Number(info.SampleWeight)),
                ("DilutionFactor", Number(info.DilutionFactor)),
                ("IstdAmount", Number(info.IstdAmount)),
            };
            var userText = info.UserText ?? [];
            for (var i = 0; i < userText.Length; i++) pairs.Add(($"UserText[{i}]", userText[i]));
            return LabelValuePairs(pairs.Select(p => p.Item1).ToList(), pairs.Select(p => p.Item2).ToList());
        }

        Polarity GetPolarity(IScanFilter filter)
        {
            Polarity polarity = Polarity.Positive;
            if (PolarityType.Positive == filter.Polarity)
            {
                polarity = Polarity.Positive;
            }
            else if (PolarityType.Negative == filter.Polarity)
            {
                polarity = Polarity.Negative;
            }
            else
            {
                polarity = Polarity.Unknown;
            }
            return polarity;
        }

        Offset<AcquisitionT> StoreAcquisition(FlatBufferBuilder builder, AcquisitionProperties acquisitionProperties, IScanFilter filter)
        {
            VectorOffset voltagesOffset = default;
            if (acquisitionProperties.CompensationVoltage.Count > 0)
            {
                // Convert List<double> to float[] for FlatBuffer
                float[] voltageArray = acquisitionProperties.CompensationVoltage.Select(v => (float)v).ToArray();
                voltagesOffset = AcquisitionT.CreateCompensationVoltagesVector(builder, voltageArray);
            }
            AcquisitionT.StartAcquisitionT(builder);
            AcquisitionT.AddInjectionTime(builder, (float)acquisitionProperties.InjectionTime);
            if (acquisitionProperties.CompensationVoltage.Count > 0)
            {
                AcquisitionT.AddCompensationVoltages(builder, voltagesOffset);
            }
            AcquisitionT.AddLowMz(builder, acquisitionProperties.LowMZ);
            AcquisitionT.AddHighMz(builder, acquisitionProperties.HighMZ);
            AcquisitionT.AddMassAnalyzer(builder, acquisitionProperties.Analyzer);
            AcquisitionT.AddScanEvent(builder, acquisitionProperties.ScanEventNumber);
            AcquisitionT.AddIonizationMode(builder, AcquisitionProperties.CastIonizationMode(filter.IonizationMode));
            if (acquisitionProperties.Resolution.HasValue) {
                AcquisitionT.AddResolution(builder, acquisitionProperties.Resolution.Value);
            }
            var acquisitionOffset = AcquisitionT.EndAcquisitionT(builder);
            return acquisitionOffset;
        }

        Offset<PrecursorT> StorePrecursor(FlatBufferBuilder builder, PrecursorProperties precursorProps)
        {
            var dis1 = DissociationMethod.Unknown;
            var dis2 = DissociationMethod.Unknown;
            var eng1 = 0.0;
            var eng2 = 0.0;
            var suppl1 = false;
            var suppl2 = false;
            if (precursorProps.Activation.Count > 0)
            {
                dis1 = precursorProps.Activation[0].Dissociation;
                eng1 = precursorProps.Activation[0].Energy;
                suppl1 = precursorProps.Activation[0].IsSupplemental;
            }
            if (precursorProps.Activation.Count > 1)
            {
                dis2 = precursorProps.Activation[1].Dissociation;
                eng2 = precursorProps.Activation[1].Energy;
                suppl2 = precursorProps.Activation[1].IsSupplemental;
            }
            PrecursorT.StartPrecursorT(builder);
            PrecursorT.AddMz(builder, precursorProps.MonoisotopicMZ);
            PrecursorT.AddIntensity(builder, 0.0f);
            PrecursorT.AddCharge(builder, precursorProps.PrecursorCharge);
            PrecursorT.AddParentIndex(builder, precursorProps.MasterScanNumber);
            var isoOffset = IsolationWindowT.CreateIsolationWindowT(
                builder,
                precursorProps.IsolationWindow.LowerMZ,
                precursorProps.IsolationWindow.TargetMZ,
                precursorProps.IsolationWindow.UpperMZ
            );
            PrecursorT.AddIsolationWindow(builder, isoOffset);
            var act1 = ActivationT.CreateActivationT(builder, dis1, eng1, suppl1);
            PrecursorT.AddActivation(builder, act1);
            var act2 = ActivationT.CreateActivationT(builder, dis2, eng2, suppl2);
            PrecursorT.AddActivation2(builder, act2);
            return PrecursorT.EndPrecursorT(builder);
        }

        public ByteBuffer GetFileMetadata() {
            var accessor = GetHandle();
            var builder = new FlatBufferBuilder(1024);
            var description = accessor.FileHeader.FileDescription;
            var date = accessor.FileHeader.CreationDate.ToString("o");

            SampleInformation sampleInfo = accessor.SampleInformation;
            var sampleID = sampleInfo.SampleId;
            var sampleVial = sampleInfo.Vial;
            var sampleComment = sampleInfo.Comment;
            var sampleName = sampleInfo.SampleName;

            var counts = new uint[10];
            foreach(var (k, v) in MSLevelCounts) {
                counts[k - 1] = v;
            }

            var dateOffset = builder.CreateString(date);

            var sampleIDOffset = builder.CreateString(sampleID);
            var sampleNameOffset = builder.CreateString(sampleName);
            var sampleVialOffset = builder.CreateString(sampleVial);
            var sampleCommentOffset = builder.CreateString(sampleComment);

            var pathOffset = builder.CreateString(Path);
            var countsOffset = FileDescriptionT.CreateSpectraPerMsLevelVector(builder, counts);

            StringOffset[] headerOffsets = new StringOffset[Headers.Length];
            for(var i = 0; i < Headers.Length; i++) {
                var header = Headers[i];
                var offset = builder.CreateString(header.Label);
                headerOffsets[i] = offset;
            }
            var headersOffset = FileDescriptionT.CreateTrailerHeadersVector(builder, headerOffsets);

            FileDescriptionT.StartFileDescriptionT(builder);
            FileDescriptionT.AddCreationDate(builder, dateOffset);
            FileDescriptionT.AddSampleId(builder, sampleIDOffset);
            FileDescriptionT.AddSampleComment(builder, sampleCommentOffset);
            FileDescriptionT.AddSampleName(builder, sampleNameOffset);
            FileDescriptionT.AddSampleVial(builder, sampleVialOffset);
            FileDescriptionT.AddSourceFile(builder, pathOffset);
            FileDescriptionT.AddSpectraPerMsLevel(builder, countsOffset);
            FileDescriptionT.AddTrailerHeaders(builder, headersOffset);
            var fileDescOffset = FileDescriptionT.EndFileDescriptionT(builder);

            builder.Finish(fileDescOffset.Value);
            return builder.DataBuffer;
        }

        public ByteBuffer SpectrumDescriptionFor(int scanNumber) {
            return SpectrumDescriptionFor(scanNumber, IncludeSignal, CentroidSpectra);
        }

        public unsafe uint SpectrumDataIndirection(int scanNumber, bool centroidSpectra, RawVec* mzOut, RawVec* intensityOut)
        {
            var accessor = GetHandle();
            var stats = accessor.GetScanStatsForScanNumber(scanNumber);
            mzOut->Data = null;
            mzOut->Len = 0;
            intensityOut->Data = null;
            intensityOut->Len = 0;
            if (centroidSpectra && !stats.IsCentroidScan)
            {
                var stream = accessor.GetCentroidStream(scanNumber, true);
                if (stream != null && stream.Length > 0)
                {
                    var centroids = stream.GetCentroids();
                    var mzArr = Exports.AllocateRawVec((uint)centroids.Count * 8);
                    var intArr = Exports.AllocateRawVec((uint)centroids.Count * 4);

                    var mzSpan = mzArr.AsSpan();
                    var intSpan = intArr.AsSpan();
                    for(var i = 0; i < centroids.Count; i++)
                    {
                        BinaryPrimitives.WriteDoubleLittleEndian(mzSpan.Slice(i * 8), centroids[i].Mass);
                        BinaryPrimitives.WriteSingleLittleEndian(intSpan.Slice(i * 4), (float)centroids[i].Intensity);
                    }
                    *mzOut = mzArr;
                    *intensityOut = intArr;
                    return (uint)centroids.Count;
                }
                else
                {
                    var centroids = accessor.GetSimplifiedCentroids(scanNumber);
                    var n = centroids.Masses.Length;
                    if (n == 0)
                    {
                        return 0;
                    }
                    var mzArr = Exports.AllocateRawVec((uint)n * 8);
                    var intArr = Exports.AllocateRawVec((uint)n * 4);
                    var mzSpan = mzArr.AsSpan();
                    var intSpan = intArr.AsSpan();
                    for (var i = 0; i < n; i++)
                    {
                        BinaryPrimitives.WriteDoubleLittleEndian(mzSpan.Slice(i * 8), centroids.Masses[i]);
                        BinaryPrimitives.WriteSingleLittleEndian(intSpan.Slice(i * 4), (float)centroids.Intensities[i]);
                    }
                    *mzOut = mzArr;
                    *intensityOut = intArr;
                    return (uint)n;
                }
            }
            else
            {
                var segScan = accessor.GetSegmentedScanFromScanNumber(scanNumber);
                if (segScan.PositionCount == 0)
                {
                    return 0;
                }
                var mzArr = Exports.AllocateRawVec((uint)segScan.PositionCount * 8);
                var intArr = Exports.AllocateRawVec((uint)segScan.PositionCount * 4);

                var mzSpan = mzArr.AsSpan();
                var intSpan = intArr.AsSpan();
                for (var i = 0; i < segScan.PositionCount; i++)
                {
                    BinaryPrimitives.WriteDoubleLittleEndian(mzSpan.Slice(i * 8), segScan.Positions[i]);
                    BinaryPrimitives.WriteSingleLittleEndian(intSpan.Slice(i * 4), (float)segScan.Intensities[i]);
                }
                *mzOut = mzArr;
                *intensityOut = intArr;
                return (uint)segScan.PositionCount;
            }
        }

        public ByteBuffer SpectrumDataFor(int scanNumber, bool centroidSpectra)
        {
            var accessor = GetHandle();
            var stats = accessor.GetScanStatsForScanNumber(scanNumber);
            SpectrumMode mode;
            if (centroidSpectra)
            {
                mode = SpectrumMode.Centroid;
            }
            else
            {
                mode = stats.IsCentroidScan ? SpectrumMode.Centroid : SpectrumMode.Profile;
            }

            // Centroid spectra are usually compact, but profile spectra are much bigger
            var builder = new FlatBufferBuilder(mode == SpectrumMode.Centroid ? 8192 : 262144);
            Offset<SpectrumData> dataOffset;
            if (mode == SpectrumMode.Centroid && !centroidSpectra)
            {
                SpectrumData.StartMzVector(builder, 0);
                var mzOffset = builder.EndVector();
                SpectrumData.StartIntensityVector(builder, 0);
                var intOffset = builder.EndVector();
                dataOffset = SpectrumData.CreateSpectrumData(builder, mzOffset, intOffset);
            }
            else
            {
                dataOffset = StoreSpectrumData(scanNumber, stats, builder, accessor, centroidSpectra);
            }
            builder.Finish(dataOffset.Value);
            return builder.DataBuffer;
        }

        public ByteBuffer SpectrumDescriptionFor(int scanNumber, bool includeSignal, bool centroidSpectra)
        {
            var accessor = GetHandle();
            var stats = accessor.GetScanStatsForScanNumber(scanNumber);
            SpectrumMode mode;
            if (centroidSpectra)
            {
                mode = SpectrumMode.Centroid;
            }
            else
            {
                mode = stats.IsCentroidScan ? SpectrumMode.Centroid : SpectrumMode.Profile;
            }

            var filter = accessor.GetFilterForScanNumber(scanNumber);
            short level = MSLevelFromFilter(filter);
            Polarity polarity = GetPolarity(filter);

            // Centroid spectra are usually compact, but profile spectra are much bigger
            var builder = new FlatBufferBuilder(mode == SpectrumMode.Centroid ? 8192 : 262144);
            Offset<SpectrumData> dataOffset = new();

            if (includeSignal)
            {
                dataOffset = StoreSpectrumData(scanNumber, stats, builder, accessor, centroidSpectra);
            }

            ScanMode modeT = (ScanMode)(byte)filter.ScanMode;
            var filterString = filter.ToString();
            var filterStringOffset = builder.CreateString(filterString);

            var (precursorPropsOf, acquisitionProperties) = ExtractPrecursorAndTrailerMetadata(scanNumber, level, filter, accessor, stats);


            var acquisitionOffset = StoreAcquisition(builder, acquisitionProperties, filter);
            var precursorOffsets = precursorPropsOf.Select(p => StorePrecursor(builder, p)).ToArray();
            var precursorEnd = builder.CreateVectorOfTables(precursorOffsets);

            SpectrumDescription.StartSpectrumDescription(builder);
            if (includeSignal)
            {
                SpectrumDescription.AddData(builder, dataOffset);
            }
            SpectrumDescription.AddIndex(builder, stats.ScanNumber - 1);
            SpectrumDescription.AddMsLevel(builder, (byte)level);
            SpectrumDescription.AddPolarity(builder, polarity);
            SpectrumDescription.AddMode(builder, mode);
            SpectrumDescription.AddTime(builder, stats.StartTime);
            SpectrumDescription.AddFilterString(builder, filterStringOffset);
            SpectrumDescription.AddAcquisition(builder, acquisitionOffset);
            SpectrumDescription.AddMsOrder(builder, (MSOrder)filter.MSOrder);
            SpectrumDescription.AddScanMode(builder, modeT);
            if (level > 1)
            {
                SpectrumDescription.AddPrecursors(builder, precursorEnd);
            }
            var description = SpectrumDescription.EndSpectrumDescription(builder);
            builder.Finish(description.Value);
            return builder.DataBuffer;
        }

        public ByteBuffer StatusLogs() {
            var accessor = GetHandle();

            var builder = new FlatBufferBuilder(262144);

            var floatLogs = new Dictionary<string, StatusLog<double>>();
            var intLogs = new Dictionary<string, StatusLog<long>>();
            var stringLogs = new Dictionary<string, StatusLog<string>>();
            var boolLogs = new Dictionary<string, StatusLog<bool>>();

            var nEntries = accessor.GetStatusLogEntriesCount();

            for(var i = 0; i < nEntries; i++) {
                var logsFor = accessor.GetStatusLogEntry(i);

                foreach(var (datum, header) in logsFor.Values.Zip(accessor.GetStatusLogHeaderInformation())) {
                    var dType = header.DataType;
                    if (dType == GenericDataTypes.NULL)
                    {
                        continue;
                    }
                    switch (dType)
                    {
                        case GenericDataTypes.YESNO:
                        case GenericDataTypes.ONOFF:
                            {
                                if (!boolLogs.ContainsKey(header.Label))
                                {
                                    boolLogs.Add(header.Label, new StatusLog<bool>(header.Label));
                                }

                                boolLogs[header.Label].Add((bool)datum, logsFor.Time);
                                break;
                            }
                        case GenericDataTypes.Bool:
                            {
                                if (!boolLogs.ContainsKey(header.Label))
                                {
                                    boolLogs.Add(header.Label, new StatusLog<bool>(header.Label));
                                }

                                boolLogs[header.Label].Add((bool)datum, logsFor.Time);
                                break;
                            }
                        case GenericDataTypes.CHAR:
                            {
                                if (!stringLogs.ContainsKey(header.Label))
                                {
                                    stringLogs.Add(header.Label, new StatusLog<string>(header.Label));
                                }
                                stringLogs[header.Label].Add(datum.ToString(), logsFor.Time);
                                break;
                            }
                        case GenericDataTypes.CHAR_STRING:
                            {
                                if (!stringLogs.ContainsKey(header.Label))
                                {
                                    stringLogs.Add(header.Label, new StatusLog<string>(header.Label));
                                }
                                stringLogs[header.Label].Add(datum.ToString(), logsFor.Time);
                                break;
                            }
                        case GenericDataTypes.WCHAR_STRING:
                            {
                                if (!stringLogs.ContainsKey(header.Label))
                                {
                                    stringLogs.Add(header.Label, new StatusLog<string>(header.Label));
                                }
                                stringLogs[header.Label].Add((string)datum, logsFor.Time);
                                break;
                            }
                        case GenericDataTypes.FLOAT:
                            {
                                if (!floatLogs.ContainsKey(header.Label))
                                {
                                    floatLogs.Add(header.Label, new StatusLog<double>(header.Label));
                                }

                                floatLogs[header.Label].Add((float)datum, logsFor.Time);
                                break;
                            }
                        case GenericDataTypes.DOUBLE:
                            {
                                if (!floatLogs.ContainsKey(header.Label))
                                {
                                    floatLogs.Add(header.Label, new StatusLog<double>(header.Label));
                                }
                                floatLogs[header.Label].Add((double)datum, logsFor.Time);
                                break;
                            }
                        case GenericDataTypes.Int:
                            {
                                if (!intLogs.ContainsKey(header.Label))
                                {
                                    intLogs.Add(header.Label, new StatusLog<long>(header.Label));
                                }
                                intLogs[header.Label].Add((int)datum, logsFor.Time);
                                break;
                            }
                        case GenericDataTypes.ULONG:
                            {

                                if (!intLogs.ContainsKey(header.Label))
                                {
                                    intLogs.Add(header.Label, new StatusLog<long>(header.Label));
                                }
                                intLogs[header.Label].Add((uint)datum, logsFor.Time);
                                break;
                            }
                        case GenericDataTypes.SHORT:
                            {
                                if (!intLogs.ContainsKey(header.Label))
                                {
                                    intLogs.Add(header.Label, new StatusLog<long>(header.Label));
                                }
                                intLogs[header.Label].Add((short)datum, logsFor.Time);
                                break;
                            }
                        case GenericDataTypes.USHORT:
                            {
                                if (!intLogs.ContainsKey(header.Label))
                                {
                                    intLogs.Add(header.Label, new StatusLog<long>(header.Label));
                                }
                                intLogs[header.Label].Add((ushort)datum, logsFor.Time);
                                break;
                            }
                        default:
                            {
                                System.Console.Error.WriteLine("Skipping {0} {1}", header.Label, header.DataType);
                                break;
                            }
                    }
                }
            }

            var floatLogOffsets = new List<Offset<StatusLogFloatT>>();
            foreach(var log in floatLogs.Values) {
                var nameOffset = builder.CreateString(log.Name);
                var timeOffset = StatusLogFloatT.CreateTimesVector(builder, log.Time.ToArray());
                var dataOffset = StatusLogFloatT.CreateValuesVector(builder, log.Data.ToArray());
                var tOffset = StatusLogFloatT.CreateStatusLogFloatT(builder, nameOffset, timeOffset, dataOffset);
                floatLogOffsets.Add(tOffset);
            }

            var intLogOffsets = new List<Offset<StatusLogIntT>>();
            foreach (var log in intLogs.Values)
            {
                var nameOffset = builder.CreateString(log.Name);
                var timeOffset = StatusLogIntT.CreateTimesVector(builder, log.Time.ToArray());
                var dataOffset = StatusLogIntT.CreateValuesVector(builder, log.Data.ToArray());
                var tOffset = StatusLogIntT.CreateStatusLogIntT(builder, nameOffset, timeOffset, dataOffset);
                intLogOffsets.Add(tOffset);
            }

            var boolLogOffsets = new List<Offset<StatusLogBoolT>>();
            foreach (var log in boolLogs.Values)
            {
                var nameOffset = builder.CreateString(log.Name);
                var timeOffset = StatusLogBoolT.CreateTimesVector(builder, log.Time.ToArray());
                var dataOffset = StatusLogBoolT.CreateValuesVector(builder, log.Data.ToArray());
                var tOffset = StatusLogBoolT.CreateStatusLogBoolT(builder, nameOffset, timeOffset, dataOffset);
                boolLogOffsets.Add(tOffset);
            }

            var stringLogOffsets = new List<Offset<StatusLogStringT>>();
            foreach (var log in stringLogs.Values)
            {
                var nameOffset = builder.CreateString(log.Name);
                var timeOffset = StatusLogStringT.CreateTimesVector(builder, log.Time.ToArray());
                var stringOffsets = new StringOffset [log.Data.Count];
                for(var i = 0; i < log.Data.Count; i++) {
                    stringOffsets[i] = builder.CreateString(log.Data[i]);
                }
                var dataOffset = StatusLogStringT.CreateValuesVector(builder, stringOffsets);
                var tOffset = StatusLogStringT.CreateStatusLogStringT(builder, nameOffset, timeOffset, dataOffset);
                stringLogOffsets.Add(tOffset);
            }

            var boolVecOffset = StatusLogCollectionT.CreateBoolLogsVector(builder, boolLogOffsets.ToArray());
            var floatVecOffset = StatusLogCollectionT.CreateFloatLogsVector(builder, floatLogOffsets.ToArray());
            var intVecOffset = StatusLogCollectionT.CreateIntLogsVector(builder, intLogOffsets.ToArray());
            var stringVecOffset = StatusLogCollectionT.CreateStringLogsVector(builder, stringLogOffsets.ToArray());
            var offset = StatusLogCollectionT.CreateStatusLogCollectionT(builder, floatVecOffset, boolVecOffset, intVecOffset, stringVecOffset);

            builder.Finish(offset.Value);
            return builder.DataBuffer;
        }

        private void BuildScanTypeMap()
        {
            var accessor = GetHandle();
            Dictionary<short, uint> msLevelCounts = new() {
                {1, 0},
                {2, 0},
                {3, 0},
                {4, 0},
                {5, 0},
                {6, 0},
                {7, 0},
                {8, 0},
                {9, 0},
                {10, 0},
            };
            Dictionary<int, List<int?>> previousMSLevels = new();
            Dictionary<short, int?> lastMSLevels = new() {
                {1, null},
                {2, null},
                {3, null},
                {4, null},
                {5, null},
                {6, null},
                {7, null},
                {8, null},
                {9, null},
                {10, null},
            };

            var last = LastSpectrum();
            for (var i = FirstSpectrum(); i <= last; i++)
            {
                var filter = accessor.GetFilterForScanNumber(i);
                var msLevel = MSLevelFromFilter(filter);

                msLevelCounts[msLevel] += 1;

                List<int?> backwards = new();
                for (short j = 1; j < msLevel + 1; j++)
                {
                    var o = lastMSLevels[j];
                    backwards.Add(o);
                }
                previousMSLevels[i] = backwards;

                lastMSLevels[msLevel] = i;
            }

            // PreviousMSLevels = previousMSLevels;
            MSLevelCounts = msLevelCounts;
        }

        private RawFileReaderError Configure()
        {
            var accessor = GetHandleRaw();
            if (!File.Exists(Path))
            {
                return RawFileReaderError.FileNotFound;
            }
            if (accessor.IsError)
            {
                return RawFileReaderError.InvalidFormat;
            }
            else
            {
                accessor.SelectInstrument(Device.MS, 1);
            }
            InstrumentConfigsByComponents = FindAllMassAnalyzers();
            BuildScanTypeMap();

            var headers = accessor.GetTrailerExtraHeaderInformation();
            for (var i = 0; i < headers.Length; i++)
            {
                var header = headers[i];
                var label = header.Label.TrimEnd(':');
                TrailerMap[label] = i;
            }
            Headers = headers;
            return RawFileReaderError.Ok;
        }
    }

    public static class Exports
    {
        private static unsafe delegate*<nuint, RawVec*, void> ForeignAllocateMemory;

        private static Dictionary<IntPtr, ReaderLease> OpenHandles = new();
        private static IntPtr HandleCounter = 1;

        [UnmanagedCallersOnly(EntryPoint = "rawfilereader_set_memory_allocator")]
        public static unsafe void SetForeignAllocateMemory(delegate*<nuint, RawVec*, void> allocateMemory) => ForeignAllocateMemory = allocateMemory;

        public static unsafe RawVec AllocateRawVec(nuint size)
        {
            var vec = new RawVec();
            ForeignAllocateMemory(size, &vec);
            return vec;
        }

        private unsafe static RawVec MemoryToRawVec(Span<byte> buffer, nuint size)
        {
            var vec = new RawVec();
            ForeignAllocateMemory(size, &vec);

            if ((IntPtr)vec.Data == IntPtr.Zero)
            {
                return vec;
            }
            fixed (byte* buf = buffer)
            {
                vec.Len = size;
                Unsafe.CopyBlock(vec.Data, buf, (uint)size);
                // Buffer.MemoryCopy(
                //     buf, vec.Data, vec.Capacity, vec.Len
                // );

            }
            return vec;
        }

        private unsafe static RawVec BufferToRustVec(byte[] buffer, nuint size)
        {
            var vec = new RawVec();
            ForeignAllocateMemory(size, &vec);

            if ((IntPtr)vec.Data == IntPtr.Zero)
            {
                return vec;
            }

            fixed (byte* buf = buffer)
            {
                vec.Len = size;
                Unsafe.CopyBlock(vec.Data, buf, (uint)size);
                // Buffer.MemoryCopy(
                //     buf, vec.Data, vec.Capacity, vec.Len
                // );

            }
            return vec;
        }

        // An exception escaping an [UnmanagedCallersOnly] method terminates the host
        // process, so every export runs its body through Guard.
        private static T Guard<T>(Func<T> body, T onError)
        {
            try { return body(); }
            catch (Exception error)
            {
                Console.Error.WriteLine(error);
                return onError;
            }
        }

        private static void Guard(Action body) => Guard(() => { body(); return 0; }, 0);

        [UnmanagedCallersOnly(EntryPoint = "rawfilereader_open")]
        public static unsafe IntPtr Open(IntPtr textPtr, int textLength)
        {
            RawFileReader handle = null;
            try
            {
                var text = Marshal.PtrToStringUTF8(textPtr, textLength);
                handle = new RawFileReader(text);
                lock (OpenHandles)
                {
                    var token = HandleCounter++;
                    OpenHandles.Add(token, new ReaderLease(handle));
                    return token;
                }
            }
            catch (Exception)
            {
                handle?.Dispose();
                return IntPtr.Zero;
            }
        }

        // The registry owns one reference. Each in-flight export holds another
        // until it returns, so a concurrent Close cannot invalidate its accessor.
        private sealed class ReaderLease : IDisposable
        {
            public readonly RawFileReader Reader;
            private int references = 1;

            public ReaderLease(RawFileReader reader) => Reader = reader;

            public static ReaderLease Acquire(IntPtr token)
            {
                lock (OpenHandles)
                {
                    if (!OpenHandles.TryGetValue(token, out var lease)) return null;
                    System.Threading.Interlocked.Increment(ref lease.references);
                    return lease;
                }
            }

            public void Dispose()
            {
                if (System.Threading.Interlocked.Decrement(ref references) == 0)
                    Reader.Dispose();
            }
        }

        [UnmanagedCallersOnly(EntryPoint = "rawfilereader_close")]
        public static unsafe void Close(IntPtr handleToken)
        {
            ReaderLease lease;
            lock (OpenHandles)
            {
                if (!OpenHandles.Remove(handleToken, out lease)) return;
            }
            lease.Dispose();
        }

        [UnmanagedCallersOnly(EntryPoint = "rawfilereader_close_all")]
        public static unsafe void CloseAll()
        {
            ReaderLease[] leases;
            lock (OpenHandles)
            {
                leases = OpenHandles.Values.ToArray();
                OpenHandles.Clear();
            }
            foreach (var lease in leases) lease.Dispose();
        }

        [UnmanagedCallersOnly(EntryPoint = "rawfilereader_first_spectrum")]
        public static unsafe int FirstSpectrum(IntPtr handleToken)
        {
            return Guard(() =>
            {
                using var lease = ReaderLease.Acquire(handleToken);
                if (lease == null) return default;
                var reader = lease.Reader;
                return reader.FirstSpectrum();
            }, 0);
        }

        [UnmanagedCallersOnly(EntryPoint = "rawfilereader_last_spectrum")]
        public static unsafe int LastSpectrum(IntPtr handleToken)
        {
            return Guard(() =>
            {
                using var lease = ReaderLease.Acquire(handleToken);
                if (lease == null) return default;
                var reader = lease.Reader;
                return reader.LastSpectrum();
            }, 0);
        }

        [UnmanagedCallersOnly(EntryPoint = "rawfilereader_spectrum_count")]
        public static unsafe int SpectrumCount(IntPtr handleToken)
        {
            return Guard(() =>
            {
                using var lease = ReaderLease.Acquire(handleToken);
                if (lease == null) return default;
                var reader = lease.Reader;
                return reader.SpectrumCount();
            }, 0);
        }

        [UnmanagedCallersOnly(EntryPoint = "rawfilereader_status")]
        public static unsafe uint Status(IntPtr handleToken)
        {
            try
            {
                using var lease = ReaderLease.Acquire(handleToken);
                if (lease == null) return (uint)RawFileReaderError.HandleNotFound;
                var reader = lease.Reader;
                return (uint)reader.Status;
            }
            catch
            {
                return (uint)RawFileReaderError.HandleNotFound;
            }
        }

        [UnmanagedCallersOnly(EntryPoint = "rawfilereader_get_signal_loading")]
        public static unsafe uint GetSignalLoading(IntPtr handleToken)
        {
            return Guard(() =>
            {
                using var lease = ReaderLease.Acquire(handleToken);
                if (lease == null) return default;
                var reader = lease.Reader;
                return (uint)(reader.IncludeSignal ? 1 : 0);
            }, 0u);
        }

        [UnmanagedCallersOnly(EntryPoint = "rawfilereader_set_signal_loading")]
        public static unsafe void SetSignalLoading(IntPtr handleToken, uint value)
        {
            Guard(() =>
            {
                using var lease = ReaderLease.Acquire(handleToken);
                if (lease == null) return;
                var reader = lease.Reader;
                if (value == 0)
                {
                    reader.IncludeSignal = false;
                }
                else
                {
                    reader.IncludeSignal = true;
                }
            });
        }

        [UnmanagedCallersOnly(EntryPoint = "rawfilereader_get_centroiding")]
        public static unsafe uint GetCentroidSpectra(IntPtr handleToken)
        {
            return Guard(() =>
            {
                using var lease = ReaderLease.Acquire(handleToken);
                if (lease == null) return default;
                var reader = lease.Reader;
                return (uint)(reader.CentroidSpectra ? 1 : 0);
            }, 0u);
        }

        [UnmanagedCallersOnly(EntryPoint = "rawfilereader_set_centroiding")]
        public static unsafe void SetCentroidSpectra(IntPtr handleToken, uint value)
        {
            Guard(() =>
            {
                using var lease = ReaderLease.Acquire(handleToken);
                if (lease == null) return;
                var reader = lease.Reader;
                if (value == 0)
                {
                    reader.CentroidSpectra = false;
                }
                else
                {
                    reader.CentroidSpectra = true;
                }
            });
        }

        /// <summary>
        /// Get a `SpectrumDescription` FlatBuffer message for a specific spectrum from a RAW file
        /// </summary>
        /// <param name="handleToken">The token corresponding to the `RawFileReader` handle</param>
        /// <param name="scanNumber">The scan number of the spectrum to retrieve</param>
        /// <returns>A `RawVec` representing Rust-allocated memory that holds the FlatBuffer message</returns>
        [UnmanagedCallersOnly(EntryPoint = "rawfilereader_spectrum_description_for")]
        public static unsafe RawVec SpectrumDescriptionFor(IntPtr handleToken, int scanNumber)
        {
            return Guard(() =>
            {
                using var lease = ReaderLease.Acquire(handleToken);
                if (lease == null) return default;
                var reader = lease.Reader;
                var buffer = reader.SpectrumDescriptionFor(scanNumber);
                var bytes = buffer.ToSpan(buffer.Position, buffer.Length - buffer.Position);
                var size = bytes.Length;
                return MemoryToRawVec(bytes, (nuint)size);
            }, default);
        }

        /// <summary>
        /// Get a `SpectrumDescription` FlatBuffer message for a specific spectrum from a RAW file
        /// </summary>
        /// <param name="handleToken">The token corresponding to the `RawFileReader` handle</param>
        /// <param name="scanNumber">The scan number of the spectrum to retrieve</param>
        /// <param name="includeSignal">Whether or not to include the MS spectrum signal</param>
        /// <param name="centroidSpectra">Whether or not to retrieve the centroided spectrum signal</param>
        /// <returns>A `RawVec` representing Rust-allocated memory that holds the FlatBuffer message</returns>
        [UnmanagedCallersOnly(EntryPoint = "rawfilereader_spectrum_description_for_with_options")]
        public static unsafe RawVec SpectrumDescriptionForWithOptions(IntPtr handleToken, int scanNumber, int includeSignal, int centroidSpectra)
        {
            return Guard(() =>
            {
                using var lease = ReaderLease.Acquire(handleToken);
                if (lease == null) return default;
                var reader = lease.Reader;
                var buffer = reader.SpectrumDescriptionFor(scanNumber, includeSignal != 0, centroidSpectra != 0);
                var bytes = buffer.ToSpan(buffer.Position, buffer.Length - buffer.Position);
                var size = bytes.Length;
                return MemoryToRawVec(bytes, (nuint)size);
            }, default);
        }

        /// <summary>
        /// Get a `SpectrumData` FlatBuffer message for a specific spectrum from a RAW file. May be empty if
        /// a profile spectrum is requested and profile data is not available.
        /// </summary>
        /// <param name="handleToken">The token corresponding to the `RawFileReader` handle</param>
        /// <param name="scanNumber">The scan number of the spectrum to retrieve</param>
        /// <param name="centroidSpectra">Whether or not to retrieve the centroided spectrum signal</param>
        /// <returns>A `RawVec` representing Rust-allocated memory that holds the FlatBuffer message</returns>
        [UnmanagedCallersOnly(EntryPoint = "rawfilereader_spectrum_data_for")]
        public static unsafe RawVec SpectrumDataFor(IntPtr handleToken, int scanNumber, int centroidSpectra)
        {
            return Guard(() =>
            {
                using var lease = ReaderLease.Acquire(handleToken);
                if (lease == null) return default;
                var reader = lease.Reader;
                var buffer = reader.SpectrumDataFor(scanNumber, centroidSpectra != 0);
                var bytes = buffer.ToSpan(buffer.Position, buffer.Length - buffer.Position);
                var size = bytes.Length;
                return MemoryToRawVec(bytes, (nuint)size);
            }, default);
        }

        [UnmanagedCallersOnly(EntryPoint = "rawfilereader_get_spectrum_data_indirect")]
        public static unsafe uint GetSpectrumDataIndirect(IntPtr handleToken, int scanNumber, int centroidSpectra, RawVec* mzOut, RawVec* intensityOut)
        {
            return Guard(() =>
            {
                using var lease = ReaderLease.Acquire(handleToken);
                if (lease == null) return uint.MaxValue;
                var reader = lease.Reader;
                return reader.SpectrumDataIndirection(scanNumber, centroidSpectra == 1, mzOut, intensityOut);
            }, uint.MaxValue);
        }

        [UnmanagedCallersOnly(EntryPoint = "rawfilereader_advanced_packet_data_for")]
        public static unsafe RawVec AdvancedPacketDataFor(IntPtr handleToken, int scanNumber, int includeSampledNoise)
        {
            return Guard(() =>
            {
                using var lease = ReaderLease.Acquire(handleToken);
                if (lease == null) return default;
                var reader = lease.Reader;
                var buffer = reader.GetAdvancedPacketData(scanNumber, includeSampledNoise != 0);
                var bytes = buffer.ToSpan(buffer.Position, buffer.Length - buffer.Position);
                var size = bytes.Length;
                return MemoryToRawVec(bytes, (nuint)size);
            }, default);
        }

        [UnmanagedCallersOnly(EntryPoint = "rawfilereader_get_advanced_data_indirect")]
        public static unsafe uint AdvancedPacketDataIndirect(
            IntPtr handleToken,
            int scanNumber,
            RawVec* noiseOut,
            RawVec* baselineOut,
            RawVec* massOut,
            RawVec* chargeOut,
            RawVec* resolutionOut)
        {
            return Guard(() =>
            {
                using var lease = ReaderLease.Acquire(handleToken);
                if (lease == null) return default;
                var reader = lease.Reader;
                return reader.GetAdvancedPacketDataIndirect(scanNumber, noiseOut, baselineOut, massOut, chargeOut, resolutionOut);
            }, 0u);
        }

        /// <summary>
        /// Get an `InstrumentModel` FlatBuffer message describing the instrument used to acquire a RAW file
        /// </summary>
        /// <param name="handleToken">The token corresponding to the `RawFileReader` handle</param>
        /// <returns>A `RawVec` representing Rust-allocated memory that holds the FlatBuffer message</returns>
        [UnmanagedCallersOnly(EntryPoint = "rawfilereader_instrument_model")]
        public static unsafe RawVec InstrumentModel(IntPtr handleToken)
        {
            return Guard(() =>
            {
                using var lease = ReaderLease.Acquire(handleToken);
                if (lease == null) return default;
                var reader = lease.Reader;
                var buffer = reader.GetInstrumentInfo();
                var bytes = buffer.ToSpan(buffer.Position, buffer.Length - buffer.Position);
                var size = bytes.Length;
                return MemoryToRawVec(bytes, (nuint)size);
            }, default);
        }

        [UnmanagedCallersOnly(EntryPoint = "rawfilereader_file_description")]
        public static unsafe RawVec FileDescription(IntPtr handleToken)
        {
            return Guard(() =>
            {
                using var lease = ReaderLease.Acquire(handleToken);
                if (lease == null) return default;
                var reader = lease.Reader;
                var buffer = reader.GetFileMetadata();
                var bytes = buffer.ToSpan(buffer.Position, buffer.Length - buffer.Position);
                var size = bytes.Length;
                return MemoryToRawVec(bytes, (nuint)size);
            }, default);
        }

        [UnmanagedCallersOnly(EntryPoint = "rawfilereader_instrument_method")]
        public static unsafe RawVec InstrumentMethod(IntPtr handleToken, int method)
        {
            return Guard(() =>
            {
                using var lease = ReaderLease.Acquire(handleToken);
                if (lease == null) return default;
                var reader = lease.Reader;
                var buffer = reader.GetInstrumentMethodFor(method);
                var bytes = buffer.ToSpan(buffer.Position, buffer.Length - buffer.Position);
                var size = bytes.Length;
                return MemoryToRawVec(bytes, (nuint)size);
            }, default);
        }

        [UnmanagedCallersOnly(EntryPoint = "rawfilereader_instrument_method_count")]
        public static unsafe uint InstrumentMethodCount(IntPtr handleToken)
        {
            return Guard(() =>
            {
                using var lease = ReaderLease.Acquire(handleToken);
                if (lease == null) return default;
                var reader = lease.Reader;
                return reader.GetInstrumentMethodCount();
            }, 0u);
        }

        [UnmanagedCallersOnly(EntryPoint = "rawfilereader_get_tic")]
        public static unsafe RawVec GetTIC(IntPtr handleToken)
        {
            return Guard(() =>
            {
                using var lease = ReaderLease.Acquire(handleToken);
                if (lease == null) return default;
                var reader = lease.Reader;
                var buffer = reader.GetSummaryTrace(TraceType.TIC);
                var bytes = buffer.ToSpan(buffer.Position, buffer.Length - buffer.Position);
                var size = bytes.Length;
                return MemoryToRawVec(bytes, (nuint)size);
            }, default);
        }

        [UnmanagedCallersOnly(EntryPoint = "rawfilereader_get_bpc")]
        public static unsafe RawVec GetBPC(IntPtr handleToken)
        {
            return Guard(() =>
            {
                using var lease = ReaderLease.Acquire(handleToken);
                if (lease == null) return default;
                var reader = lease.Reader;
                var buffer = reader.GetSummaryTrace(TraceType.BasePeak);
                var bytes = buffer.ToSpan(buffer.Position, buffer.Length - buffer.Position);
                var size = bytes.Length;
                return MemoryToRawVec(bytes, (nuint)size);
            }, default);
        }

        /// <summary>
        /// Get a `ChromatogramCollectionT` FlatBuffer message for a `ChromatogramRequestT` message.
        /// Failures, including invalid filters and scan ranges, are reported in its `error` field.
        /// </summary>
        [UnmanagedCallersOnly(EntryPoint = "rawfilereader_get_chromatograms")]
        public static unsafe RawVec GetChromatograms(IntPtr handleToken, byte* requestPtr, int requestLength)
        {
            ByteBuffer buffer;
            try
            {
                using var lease = ReaderLease.Acquire(handleToken);
                if (lease == null) return default;
                var request = ChromatogramRequestT.GetRootAsChromatogramRequestT(
                    new ByteBuffer(new ReadOnlySpan<byte>(requestPtr, requestLength).ToArray()));
                buffer = lease.Reader.GetChromatograms(request);
            }
            catch (Exception error)
            {
                buffer = RawFileReader.ErrorCollection(RawFileReader.DescribeError(error));
            }
            try
            {
                var bytes = buffer.ToSpan(buffer.Position, buffer.Length - buffer.Position);
                return MemoryToRawVec(bytes, (nuint)bytes.Length);
            }
            catch (Exception)
            {
                return default;
            }
        }

        private static RawVec ByteBufferToRawVec(ByteBuffer buffer)
        {
            var bytes = buffer.ToSpan(buffer.Position, buffer.Length - buffer.Position);
            return MemoryToRawVec(bytes, (nuint)bytes.Length);
        }

        /// <summary>
        /// Average the scans an `AverageRequestT` message selects. Writes a `SpectrumDescription` message
        /// to `outputs->Spectrum` and, when the average has a centroid stream, a `SpectrumDescription`
        /// message of the centroids to `outputs->Centroids` and an `ExtendedSpectrumDataT` message to
        /// `outputs->Extended`.
        /// </summary>
        /// <returns>Empty on success, or the UTF-8 error message</returns>
        [UnmanagedCallersOnly(EntryPoint = "rawfilereader_average_spectra")]
        public static unsafe RawVec AverageSpectra(
            IntPtr handleToken,
            byte* requestPtr,
            int requestLength,
            AverageOutputs* outputs)
        {
            string message;
            try
            {
                using var lease = ReaderLease.Acquire(handleToken);
                if (lease == null) return default;
                var request = AverageRequestT.GetRootAsAverageRequestT(
                    new ByteBuffer(new ReadOnlySpan<byte>(requestPtr, requestLength).ToArray()));
                var (spectrum, centroids, extended, combined) = lease.Reader.AverageSpectra(request);
                outputs->Spectrum = ByteBufferToRawVec(spectrum);
                if (centroids != null) outputs->Centroids = ByteBufferToRawVec(centroids);
                if (extended != null) outputs->Extended = ByteBufferToRawVec(extended);
                outputs->ScansCombined = combined;
                return default;
            }
            catch (Exception error)
            {
                message = RawFileReader.DescribeError(error);
            }
            try
            {
                var bytes = Encoding.UTF8.GetBytes(message);
                return BufferToRustVec(bytes, (nuint)bytes.Length);
            }
            catch (Exception)
            {
                return default;
            }
        }

        [UnmanagedCallersOnly(EntryPoint = "rawfilereader_get_tune_data_count")]
        public static unsafe int GetTuneDataCount(IntPtr handleToken)
        {
            try
            {
                using var lease = ReaderLease.Acquire(handleToken);
                return lease == null ? 0 : lease.Reader.GetTuneDataCount();
            }
            catch (Exception)
            {
                return 0;
            }
        }

        /// <summary>
        /// Get a `TrailerValuesT` FlatBuffer message of the `index`-th tune data record. Empty when the
        /// index is out of range or reading fails.
        /// </summary>
        [UnmanagedCallersOnly(EntryPoint = "rawfilereader_get_tune_data")]
        public static unsafe RawVec GetTuneData(IntPtr handleToken, int index)
        {
            try
            {
                using var lease = ReaderLease.Acquire(handleToken);
                var buffer = lease?.Reader.GetTuneData(index);
                return buffer == null ? default : ByteBufferToRawVec(buffer);
            }
            catch (Exception)
            {
                return default;
            }
        }

        /// <summary>Get an `ErrorLogT` FlatBuffer message. Empty when reading fails.</summary>
        [UnmanagedCallersOnly(EntryPoint = "rawfilereader_get_error_log")]
        public static unsafe RawVec GetErrorLog(IntPtr handleToken)
        {
            try
            {
                using var lease = ReaderLease.Acquire(handleToken);
                return lease == null ? default : ByteBufferToRawVec(lease.Reader.GetErrorLog());
            }
            catch (Exception)
            {
                return default;
            }
        }

        /// <summary>Get a `TrailerValuesT` FlatBuffer message of the sample information. Empty when reading fails.</summary>
        [UnmanagedCallersOnly(EntryPoint = "rawfilereader_get_sample_information")]
        public static unsafe RawVec GetSampleInformation(IntPtr handleToken)
        {
            try
            {
                using var lease = ReaderLease.Acquire(handleToken);
                return lease == null ? default : ByteBufferToRawVec(lease.Reader.GetSampleInformation());
            }
            catch (Exception)
            {
                return default;
            }
        }

        [UnmanagedCallersOnly(EntryPoint = "rawfilereader_get_raw_trailer_values_for")]
        public static unsafe RawVec GetRawTrailerValuesFor(IntPtr handleToken, int scanNumber)
        {
            return Guard(() =>
            {
                using var lease = ReaderLease.Acquire(handleToken);
                if (lease == null) return default;
                var reader = lease.Reader;
                var buffer = reader.GetRawTrailersForScan(scanNumber);
                var bytes = buffer.ToSpan(buffer.Position, buffer.Length - buffer.Position);
                var size = bytes.Length;
                return MemoryToRawVec(bytes, (nuint)size);
            }, default);
        }

        [UnmanagedCallersOnly(EntryPoint = "rawfilereader_get_file_error_message")]
        public static unsafe RawVec GetErrorMessageFor(IntPtr handleToken)
        {
            return Guard(() =>
            {
                using var lease = ReaderLease.Acquire(handleToken);
                if (lease == null) return default;
                var reader = lease.Reader;
                var message = reader.FileErrorMessage();
                // Bad things happen if the string is length zero.
                // If the string is empty, instead operate on a string
                // of just the nul byte.
                message = message.Length == 0 ? "\0" : message;
                var bytes = Encoding.UTF8.GetBytes(message);
                var bytesSpan = bytes.AsSpan();
                var size = bytes.Length;
                return MemoryToRawVec(bytesSpan, (nuint)size);
            }, default);
        }

        [UnmanagedCallersOnly(EntryPoint = "rawfilereader_get_status_logs")]
        public static unsafe RawVec GetStatusLogs(IntPtr handleToken)
        {
            return Guard(() =>
            {
                using var lease = ReaderLease.Acquire(handleToken);
                if (lease == null) return default;
                var reader = lease.Reader;
                var buffer = reader.StatusLogs();
                var bytes = buffer.ToSpan(buffer.Position, buffer.Length - buffer.Position);
                var size = bytes.Length;
                return MemoryToRawVec(bytes, (nuint)size);
            }, default);
        }
    }
}
