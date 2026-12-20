use std::borrow::Cow;
use std::ffi::c_void;
use std::fmt::{Debug, Display};
use std::iter::{FusedIterator, ExactSizeIterator};
use std::path::PathBuf;
use std::sync::Arc;
use std::{io, ptr};
use std::ops::Deref;

use netcorehost::hostfxr::ManagedFunction;
use netcorehost::{hostfxr::AssemblyDelegateLoader, pdcstr};

use flatbuffers::{root, root_unchecked, Vector};

use dotnetrawfilereader_sys::{try_get_runtime, RawVec};

use crate::constants::{IonizationMode, MSOrder, MassAnalyzer, ScanMode, TraceType};
use crate::r#gen::{ActivationT, DissociationMethod};
use crate::schema::{
    root_as_spectrum_description, root_as_spectrum_description_unchecked, AcquisitionT,
    ChromatogramDescription as ChromatogramDescriptionT, ExtendedSpectrumDataT, FileDescriptionT,
    InstrumentMethodT, InstrumentModelT, Polarity, PrecursorT, SpectrumData as SpectrumDataT,
    SpectrumDescription, SpectrumMode, StatusLogCollectionT, TrailerValuesT,
    ChromatogramCollectionT, ChromatogramRequestT, ChromatogramRequestTArgs,
    ChromatogramTraceRequestT, ChromatogramTraceRequestTArgs, MassRangeT, ToleranceUnitsT, TraceTypeT,
    AverageRequestT, AverageRequestTArgs, ErrorLogT,
};

// try_get_runtime retains a single loader for the life of the process.
// An export missing from that assembly cannot appear on a subsequent lookup.
macro_rules! try_export {
    ($loader:expr, $name:literal, fn($($arg:ty),*) $(-> $result:ty)?) => {{
        type Export = ManagedFunction<extern "system" fn($($arg),*) $(-> $result)?>;
        static FUNCTION: std::sync::OnceLock<Result<Export, String>> = std::sync::OnceLock::new();
        FUNCTION
            .get_or_init(|| {
                $loader
                    .get_function_with_unmanaged_callers_only::<fn($($arg),*) $(-> $result)?>(
                        pdcstr!("librawfilereader.Exports, librawfilereader"),
                        pdcstr!($name),
                    )
                    .map_err(|error| format!("Failed to resolve {}: {error}", $name))
            })
            .as_ref()
            .map_err(|message| io::Error::other(message.clone()))
    }};
}

macro_rules! export {
    ($($args:tt)*) => {
        try_export!($($args)*).expect("Required managed export unavailable")
    };
}

macro_rules! view_proxy {
    ($meth:ident) => {
        pub fn $meth(&self) -> Option<&str> {
            self.view().$meth()
        }
    };
    ($meth:ident, $descr:literal) => {
        #[doc=$descr]
        pub fn $meth(&self) -> Option<&str> {
            self.view().$meth()
        }
    };
    ($meth:ident, $descr:literal, $ret:ty) => {
        #[doc=$descr]
        pub fn $meth(&self) -> $ret {
            self.view().$meth()
        }
    };
    ($meth:ident, $ret:ty) => {
        pub fn $meth(&self) -> $ret {
            self.view().$meth()
        }
    };
    ($meth:ident, $descr:literal, $ret:ty, cast) => {
        #[doc=$descr]
        pub fn $meth(&self) -> $ret {
            let data = self.view().$meth();
            #[cfg(target_endian = "big")]
            return Cow::Owned(data.iter().copied().collect());
            #[cfg(target_endian = "little")]
            return Cow::Borrowed(bytemuck::cast_slice(data.bytes()));
        }
    };
    ($meth:ident, $descr:literal, $ret:ty, optcast) => {
        #[doc=$descr]
        pub fn $meth(&self) -> $ret {
            let data = self.view().$meth();
            #[cfg(target_endian = "big")]
            return data.map(|data| Cow::Owned(data.iter().copied().collect()));
            #[cfg(target_endian = "little")]
            return data.map(|data| Cow::Borrowed(bytemuck::cast_slice(data.bytes())));
        }
    };
}

#[repr(u32)]
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
/// A set of error codes to describe how creating and using a `RawFileReader` might fail (or not).
pub enum RawFileReaderError {
    /// No problem, move along
    Ok = 0,
    /// The file path given doesn't exist
    FileNotFound,
    /// The file path given does exist, but it's not a Thermo RAW file
    InvalidFormat,
    /// The handle provided doesn't exist, someone is doing something odd like making a new [`RawFileReader`]
    /// somehow other than [`RawFileReader::open`]
    HandleNotFound,
    /// Some other error occurred
    Error = 999,
}

impl Display for RawFileReaderError {
    fn fmt(&self, f: &mut std::fmt::Formatter<'_>) -> std::fmt::Result {
        write!(f, "{:?}", self)
    }
}

impl std::error::Error for RawFileReaderError {}

impl From<u32> for RawFileReaderError {
    fn from(value: u32) -> Self {
        match value {
            0 => Self::Ok,
            1 => Self::FileNotFound,
            2 => Self::InvalidFormat,
            3 => Self::HandleNotFound,
            _ => Self::Error,
        }
    }
}

impl ActivationT {
    /// If the activation method is a valid record or not
    pub fn is_valid(&self) -> bool {
        self.dissociation_method() != DissociationMethod::Unknown && self.collision_energy() != 0.0
    }
}

impl<'a> PrecursorT<'a> {
    pub fn iter_activations(&self) -> impl Iterator<Item = &ActivationT> + '_ {
        [self.activation(), self.activation2()].into_iter().flatten().filter(|v| v.is_valid())
    }
}

#[derive()]
/// A wrapper around the `SpectrumDescription` FlatBuffer schema. It mirrors the data
/// stored there-in.
pub struct RawSpectrum {
    data: RawVec<u8>,
}

impl Debug for RawSpectrum {
    fn fmt(&self, f: &mut std::fmt::Formatter<'_>) -> std::fmt::Result {
        f.debug_struct("RawSpectrum")
            .field("data-size", &self.data.len())
            .finish()
    }
}

impl RawSpectrum {
    /// Create a new [`RawSpectrum`] by wrapping an owning memory buffer
    pub fn new(data: RawVec<u8>) -> Self {
        Self { data }
    }

    /// Check that the buffer is a valid `SpectrumDescription`
    pub fn check(&self) -> bool {
        root_as_spectrum_description(&self.data).is_ok()
    }

    /// View the underlying buffer as a `SpectrumDescription`
    pub fn view(&self) -> SpectrumDescription<'_> {
        unsafe { root_as_spectrum_description_unchecked(&self.data) }
    }

    /// Generate the "native ID" string format for the spectrum
    pub fn native_id(&self) -> String {
        format!(
            "controllerType=0 controllerNumber=1 scan={}",
            self.index() + 1
        )
    }

    /// The 0-base index of the spectrum
    pub fn index(&self) -> usize {
        self.view().index() as usize
    }

    /// The MS exponentiation level
    pub fn ms_level(&self) -> u8 {
        self.view().ms_level()
    }

    /// The scan start time, in minutes
    pub fn time(&self) -> f64 {
        self.view().time()
    }

    /// Whether the spectrum is positive or negative mode.
    /// [`Polarity`] is a FlatBuffer enum
    pub fn polarity(&self) -> Polarity {
        self.view().polarity()
    }

    /// Whether the spectrum is profile or centroid.
    /// [`SpectrumMode`] is a FlatBuffer enum
    pub fn mode(&self) -> SpectrumMode {
        self.view().mode()
    }

    pub fn precursors(&self) -> Option<Vector<'_, flatbuffers::ForwardsUOffset<PrecursorT<'_>>>> {
        self.view().precursors()
    }

    pub fn precursor(&self) -> Option<PrecursorT<'_>> {
        self.precursors().iter().flatten().next()
    }

    pub fn ms_order(&self) -> MSOrder {
        MSOrder::from(self.view().ms_order().0)
    }

    pub fn scan_mode(&self) -> ScanMode {
        ScanMode::from(self.view().scan_mode().0)
    }

    /// Retrieve a view of the spectrum array data in a raw
    /// [`SpectrumDataT`] FlatBuffer struct, which is less expressive
    /// than [`SpectrumData`].
    ///
    /// This will be absent if signal loading is disabled with [`RawFileReader::set_signal_loading`].
    /// This returns a raw FlatBuffer struct. See the [schema](https://github.com/mobiusklein/thermorawfilereader.rs/blob/main/schema/schema.fbs) for more details
    pub fn data_raw(&self) -> Option<SpectrumDataT<'_>> {
        self.view().data()
    }

    /// Retrieve a view of the spectrum array data as a [`SpectrumData`],
    /// which will try to decode the m/z and intensity vectors and expose
    /// them as Rust-interpretable slices.
    ///
    /// This will be absent if signal loading is disabled with [`RawFileReader::set_signal_loading`].
    pub fn data(&self) -> Option<SpectrumData<'_>> {
        if let Some(d) = self.view().data() {
            if let Some(m) = d.mz() {
                if let Some(i) = d.intensity() {
                    return Some(SpectrumData {
                        mz: m,
                        intensity: i,
                    });
                }
            }
        }
        return None;
    }

    /// Get the spectrum's filter string as a raw string. It's format is controlled
    /// by Thermo and some information has already been extracted into other fields.
    /// Some usecases still require parsing it directly as a string.
    pub fn filter_string(&self) -> Option<&str> {
        self.view().filter_string()
    }

    /// Get less essential information about *how* the spectrum was acquired.
    ///
    /// This is a raw FlatBuffer struct. See the [schema](https://github.com/mobiusklein/thermorawfilereader.rs/blob/main/schema/schema.fbs) for more details.
    pub fn acquisition(&self) -> Option<AcquisitionT<'_>> {
        self.view().acquisition()
    }
}

/// A [`SpectrumData`]-like type that instead of using FlatBuffers uses
/// owned [`RawVec`] of little endian bytes for m/z (f64) and intensity (f32)
/// arrays.
///
/// This allocation strategy lets us take direct ownership of those bytes
/// and doing things with them. It also makes it easier to transfer between
/// .NET and Rust by allocating a single buffer once, without needing to
/// go through the incremental buffer growing because *another* part of the
/// buffer structure grew.
pub struct OwnedSpectrumData {
    mz_array: RawVec<u8>,
    intensity_array: RawVec<u8>,
    size: usize
}

impl OwnedSpectrumData {
    pub(crate) fn new(mz_array: RawVec<u8>, intensity_array: RawVec<u8>, size: usize) -> Self {
        Self { mz_array, intensity_array, size }
    }

    /// Get the number of values in the parallel arrays
    pub fn len(&self) -> usize {
        self.size
    }

    /// Test if the arrays are empty
    pub fn is_empty(&self) -> bool {
        self.size == 0
    }

    /// Get a reference to the m/z byte array
    pub fn mz_le_bytes(&self) -> &[u8] {
        &self.mz_array
    }

    /// Get a reference to the intensity byte array
    pub fn intensity_le_bytes(&self) -> &[u8] {
        &self.intensity_array
    }

    /// Convert the internal memory representation into little endian `Vec<u8>` for
    /// the m/z and intensity arrays
    pub fn into_le_bytes(self) -> (Vec<u8>, Vec<u8>) {
        (self.mz_array.into_vec(), self.intensity_array.into_vec())
    }

    /// Get an iterator over (m/z, intensity) point pairs
    pub fn iter(&self) -> impl Iterator<Item = (f64, f32)> + ExactSizeIterator + '_ {
        let (it, _) = self.mz_array.as_chunks::<8>();
        let mzs = it.into_iter().map(|v| f64::from_le_bytes(*v));
        let (it, _) = self.intensity_array.as_chunks::<4>();
        let intensities = it.into_iter().map(|v| f32::from_le_bytes(*v));
        mzs.zip(intensities)
    }

    /// Get an architecture-correct m/z array
    #[cfg(target_endian = "little")]
    pub fn mz(&self) -> Cow<'_, [f64]> {
        let d = self.mz_array.deref();
        if d.is_empty() {
            return Cow::Borrowed(&[])
        }
        let v = bytemuck::cast_slice::<u8, f64>(d);
        Cow::Borrowed(v)
    }

    /// Get an architecture-correct m/z array
    #[cfg(target_endian = "big")]
    pub fn mz(&self) -> Cow<'_, [f64]> {
        let d = self.mz_array.deref();
        if d.is_empty() {
            return Cow::Borrowed(&[])
        }
        let (vs, trailer) = d.as_chunks::<8>();
        if !trailer.is_empty() {
            panic!("m/z array buffer expected to be perfectly divisible by 8, had {}, {} bytes left over", self.mz_array.len(), trailer.len())
        }
        let values: Vec<_> = vs.iter().map(|v| f64::from_le_bytes(*v)).collect();
        Cow::Owned(values)
    }

    /// Get an architecture-correct intensity array
    #[cfg(target_endian = "little")]
    pub fn intensity(&self) -> Cow<'_, [f32]> {
        let d = self.intensity_array.deref();
        if d.is_empty() {
            return Cow::Borrowed(&[])
        }
        let v = bytemuck::cast_slice::<u8, f32>(&d);
        Cow::Borrowed(v)
    }

    /// Get an architecture-correct intensity array
    #[cfg(target_endian = "big")]
    pub fn intensity(&self) -> Cow<'_, [f32]> {
        let d = self.intensity_array.deref();
        if d.is_empty() {
            return Cow::Borrowed(&[])
        }
        let (vs, trailer) = d.as_chunks::<4>();
        if !trailer.is_empty() {
            panic!("m/z array buffer expected to be perfectly divisible by 4, had {}, {} bytes left over", self.mz_array.len(), trailer.len())
        }
        let values: Vec<_> = vs.iter().map(|v| f32::from_le_bytes(*v)).collect();
        Cow::Owned(values)
    }
}

/// A sub-set of a [`RawSpectrum`] corresponding to the m/z and intensity arrays
/// of a mass spectrum. All data is borrowed internally from the [`RawSpectrum`]'s
/// buffer.
#[derive(Debug)]
pub struct SpectrumData<'a> {
    mz: Vector<'a, f64>,
    intensity: Vector<'a, f32>,
}

impl<'a> SpectrumData<'a> {
    /// The m/z array of the spectrum
    pub fn mz(&self) -> Cow<'a, [f64]> {
        #[cfg(target_endian = "big")]
        return Cow::Owned(self.mz.iter().copied().collect());
        #[cfg(target_endian = "little")]
        Cow::Borrowed(bytemuck::cast_slice(self.mz.bytes()))
    }

    /// The intensity array of the spectrum
    pub fn intensity(&self) -> Cow<'a, [f32]> {
        #[cfg(target_endian = "big")]
        return Cow::Owned(self.intensity.iter().copied().collect());
        #[cfg(target_endian = "little")]
        Cow::Borrowed(bytemuck::cast_slice(self.intensity.bytes()))
    }

    pub fn iter(
        &self,
    ) -> std::iter::Zip<flatbuffers::VectorIter<'a, f64>, flatbuffers::VectorIter<'a, f32>> {
        let it = self.mz.iter().zip(self.intensity.iter());
        it
    }

    pub fn len(&self) -> usize {
        self.mz.len()
    }

    pub fn is_empty(&self) -> bool {
        self.mz.is_empty()
    }
}

impl<'a> IntoIterator for SpectrumData<'a> {
    type Item = (f64, f32);

    type IntoIter =
        std::iter::Zip<flatbuffers::VectorIter<'a, f64>, flatbuffers::VectorIter<'a, f32>>;

    fn into_iter(self) -> Self::IntoIter {
        self.iter()
    }
}

pub struct TrailerValues {
    data: RawVec<u8>,
}

impl Debug for TrailerValues {
    fn fmt(&self, f: &mut std::fmt::Formatter<'_>) -> std::fmt::Result {
        let items: Vec<_> = self.iter().collect();
        f.debug_struct("TrailerValues")
            .field("data-size", &self.data.len())
            .field("entries", &items)
            .finish()
    }
}

/// A single Trailer Extra value entry.
///
/// This borrows its storage from the original buffer.
#[derive(Debug, Clone, Copy)]
pub struct TrailerValue<'a> {
    /// The human-readable label for this trailer
    pub label: &'a str,
    /// The raw value string for this trailer
    pub value: &'a str,
}

impl TrailerValues {
    pub fn new(data: RawVec<u8>) -> Self {
        Self { data }
    }

    /// Check that the buffer is a valid `TrailerValuesT`
    pub fn check(&self) -> bool {
        root::<TrailerValuesT>(&self.data).is_ok()
    }

    /// View the underlying buffer as a `TrailerValuesT`
    pub fn view(&self) -> TrailerValuesT<'_>{
        unsafe { root_unchecked::<TrailerValuesT>(&self.data) }
    }

    pub fn len(&self) -> usize {
        self.view()
            .trailers()
            .into_iter()
            .next()
            .map(|v| v.len())
            .unwrap_or_default()
    }

    pub fn is_empty(&self) -> bool {
        self.view().trailers().is_some_and(|v| v.is_empty())
    }

    pub fn iter(&self) -> impl Iterator<Item = TrailerValue<'_>> + '_ {
        self.view()
            .trailers()
            .into_iter()
            .flatten()
            .map(|i| -> TrailerValue<'_> {
                TrailerValue {
                    label: i.label().unwrap(),
                    value: i.value().unwrap(),
                }
            })
    }

    pub fn get(&self, index: usize) -> Option<TrailerValue<'_>> {
        self.view().trailers().into_iter().next().and_then(|vec| {
            if index >= vec.len() {
                None
            } else {
                let i = vec.get(index);
                Some(TrailerValue {
                    label: i.label().unwrap(),
                    value: i.value().unwrap(),
                })
            }
        })
    }

    pub fn get_label(&self, label: &str) -> Option<TrailerValue<'_>> {
        self.iter().find(|i| i.label == label)
    }
}

pub struct ExtendedSpectrumData {
    data: RawVec<u8>,
}

impl ExtendedSpectrumData {
    pub fn new(data: RawVec<u8>) -> Self {
        Self { data }
    }

    /// Check that the buffer is a valid `ExtendedSpectrumData`
    pub fn check(&self) -> bool {
        root::<ExtendedSpectrumDataT>(&self.data).is_ok()
    }

    /// View the underlying buffer as a `ExtendedSpectrumData`
    pub fn view(&self) -> ExtendedSpectrumDataT<'_> {
        unsafe { root_unchecked::<ExtendedSpectrumDataT>(&self.data) }
    }

    view_proxy!(
        noise,
        "Access the peak-local noise array, if available",
        Option<Cow<'_, [f32]>>,
        optcast
    );

    view_proxy!(
        baseline,
        "Access the baseline signal array, if available",
        Option<Cow<'_, [f32]>>,
        optcast
    );

    view_proxy!(
        charge,
        "Access the peak charge array, if available",
        Option<Cow<'_, [f32]>>,
        optcast
    );

    view_proxy!(
        resolution,
        "Access the peak resolution array, if available",
        Option<Cow<'_, [f32]>>,
        optcast
    );

    view_proxy!(
        sampled_noise,
        "Access the sampled noise array, if available",
        Option<Cow<'_, [f32]>>,
        optcast
    );

    view_proxy!(
        sampled_noise_baseline,
        "Access the sampled noise baseline array, if available",
        Option<Cow<'_, [f32]>>,
        optcast
    );

    view_proxy!(
        sampled_noise_mz,
        "Access the sampled noise m/z array, if available",
        Option<Cow<'_, [f32]>>,
        optcast
    );

    /// Access the per-peak CommonCore `PeakOptions` bits, if available. Reference
    /// (lock mass) peaks have bit 16 set and exception peaks bit 8.
    pub fn flags(&self) -> Option<&[u8]> {
        self.view().flags().map(|flags| flags.bytes())
    }
}

/// The signal trace of a chromatogram
pub struct ChromatogramData<'a> {
    time: Vector<'a, f64>,
    intensity: Vector<'a, f32>,
}

impl<'a> ChromatogramData<'a> {
    /// The time array of the spectrum, in minutes
    pub fn time(&self) -> Cow<'a, [f64]> {
        #[cfg(target_endian = "big")]
        return Cow::Owned(self.time.iter().copied().collect());
        #[cfg(target_endian = "little")]
        Cow::Borrowed(bytemuck::cast_slice(self.time.bytes()))
    }

    /// The intensity array of the spectrum
    pub fn intensity(&self) -> Cow<'a, [f32]> {
        #[cfg(target_endian = "big")]
        return Cow::Owned(self.intensity.iter().copied().collect());
        #[cfg(target_endian = "little")]
        Cow::Borrowed(bytemuck::cast_slice(self.intensity.bytes()))
    }

    /// Iterate over time-intensity pairs
    pub fn iter(
        &self,
    ) -> std::iter::Zip<flatbuffers::VectorIter<'a, f64>, flatbuffers::VectorIter<'a, f32>> {
        let it = self.time.iter().zip(self.intensity.iter());
        it
    }

    pub fn len(&self) -> usize {
        self.time.len()
    }

    pub fn is_empty(&self) -> bool {
        self.time.is_empty()
    }
}

impl<'a> IntoIterator for ChromatogramData<'a> {
    type Item = (f64, f32);

    type IntoIter =
        std::iter::Zip<flatbuffers::VectorIter<'a, f64>, flatbuffers::VectorIter<'a, f32>>;

    fn into_iter(self) -> Self::IntoIter {
        self.iter()
    }
}

/// A wrapper around the `InstrumentModel` FlatBuffer schema. It mirrors the data
/// stored there-in.
///
/// It contains a description of the instrument hardware and control software.
pub struct InstrumentModel {
    data: RawVec<u8>,
}

/// An instrument configuration is a set of hardware components
#[derive(Debug, Clone, Copy, PartialEq, Eq, Hash)]
pub struct InstrumentConfiguration {
    /// The mass analyzer used in this configuration
    pub mass_analyzer: MassAnalyzer,
    /// The ionization mode used in this configuration
    pub ionization_mode: IonizationMode,
}

impl Display for InstrumentConfiguration {
    fn fmt(&self, f: &mut std::fmt::Formatter<'_>) -> std::fmt::Result {
        write!(f, "{self:?}")
    }
}

impl InstrumentModel {
    /// Create a new [`InstrumentModel`] by wrapping an owning memory buffer
    pub fn new(data: RawVec<u8>) -> Self {
        Self { data }
    }

    /// Check that the buffer is a valid `InstrumentModelT`
    pub fn check(&self) -> bool {
        root::<InstrumentModelT>(&self.data).is_ok()
    }

    /// View the underlying buffer as a `InstrumentModelT`
    pub fn view(&self) -> InstrumentModelT<'_> {
        root::<InstrumentModelT>(&self.data).unwrap()
    }

    /// The instrument model's name as a string.
    ///
    /// The majority of instrument models map onto the PSI-MS
    /// controlled vocabulary uniquely, but not all do.
    pub fn model(&self) -> Option<&str> {
        self.view().model()
    }

    /// The instrument's name as configured by the
    /// operator.
    pub fn name(&self) -> Option<&str> {
        self.view().name()
    }

    /// The instrument's serial number as specified by
    /// the manufacturer.
    pub fn serial_number(&self) -> Option<&str> {
        self.view().serial_number()
    }

    /// The hardware version string.
    pub fn hardware_version(&self) -> Option<&str> {
        self.view().hardware_version()
    }

    /// The acquisition software version string.
    ///
    /// This corresponds to the version of Xcalibur.
    pub fn software_version(&self) -> Option<&str> {
        self.view().software_version()
    }

    /// The set of distinct instrument configuration names.
    pub fn configurations(&self) -> impl Iterator<Item = InstrumentConfiguration> + '_ {
        self.view().configurations().into_iter().flatten().map(|c| {
            let ionization_mode = c.ionization_mode().0.into();
            let mass_analyzer = c.mass_analyzer().0.into();
            InstrumentConfiguration {
                ionization_mode,
                mass_analyzer,
            }
        })
    }
}

/// A wrapper around the `FileDescription` FlatBuffer schema. It mirrors the data
/// stored there-in.
///
/// It describes the contents of the RAW file and a small amount information about
/// how it was created.
pub struct FileDescription {
    data: RawVec<u8>,
}

impl FileDescription {
    pub fn new(data: RawVec<u8>) -> Self {
        Self { data }
    }

    /// Check that the buffer is a valid `FileDescriptionT`
    pub fn check(&self) -> bool {
        root::<FileDescriptionT>(&self.data).is_ok()
    }

    /// View the underlying buffer as a `FileDescriptionT`
    pub fn view(&self) -> FileDescriptionT<'_> {
        root::<FileDescriptionT>(&self.data).unwrap()
    }

    view_proxy!(
        sample_id,
        "The sample identifier provided by the user, if one is present"
    );
    view_proxy!(
        sample_vial,
        "The sample vial name provided by the user or sample handling system, if present"
    );
    view_proxy!(
        sample_comment,
        "The comment describing the sample as provided by the user, if present"
    );
    view_proxy!(
        sample_name,
        "The sample name provided by the user, if one is present"
    );
    view_proxy!(
        source_file,
        "The name of the RAW file being described, as it was recorded by the control software"
    );
    view_proxy!(
        creation_date,
        "The date the RAW file was created, or that the instrument run was performed"
    );

    /// The number of spectra at MS levels 1-10.
    ///
    /// This returns a [`flatbuffers::Vector`] of counts where index `i` corresponds
    /// to the number of MS level `i+1` spectra in the RAW file.
    pub fn spectra_per_ms_level(&self) -> Option<flatbuffers::Vector<'_, u32>> {
        self.view().spectra_per_ms_level()
    }

    /// Trailer headers for the RAW file.
    pub fn trailer_headers(&self) -> Option<Vector<'_, flatbuffers::ForwardsUOffset<&str>>> {
        self.view().trailer_headers()
    }
}

/// The text describing how the instrument was told to operate.
///
/// The text is rendered however the particular instrument reads or
/// presents it, and no consistent formatting can be expected.
///
/// There can be multiple methods per file, such as a chromatography
/// method and a mass spectrometry method. The chromatography method
/// is usually the 0th method and the mass spectrometry method is the
/// 1st method.
pub struct InstrumentMethod {
    data: RawVec<u8>,
}

impl InstrumentMethod {
    pub fn new(data: RawVec<u8>) -> Self {
        Self { data }
    }

    /// Check that the buffer is a valid `InstrumentMethodT`
    pub fn check(&self) -> bool {
        root::<InstrumentMethodT>(&self.data).is_ok()
    }

    /// View the underlying buffer as a `InstrumentMethodT`
    pub fn view(&self) -> InstrumentMethodT<'_> {
        root::<InstrumentMethodT>(&self.data).unwrap()
    }

    pub fn index(&self) -> u8 {
        self.view().index()
    }

    pub fn text(&self) -> Option<&str> {
        self.view().text()
    }
}

/// Describes a chromatogram, which is a signal over time.
///
/// The time unit is always in *minutes*, but the signal intensity's
/// unit depends upon the trace type, `TraceTypeT`.
pub struct ChromatogramDescription {
    data: RawVec<u8>,
}

impl ChromatogramDescription {
    pub fn new(data: RawVec<u8>) -> Self {
        Self { data }
    }

    /// Check that the buffer is a valid `ChromatogramDescriptionT`
    pub fn check(&self) -> bool {
        root::<ChromatogramDescriptionT>(&self.data).is_ok()
    }

    /// View the underlying buffer as a `ChromatogramDescriptionT`
    pub fn view(&self) -> ChromatogramDescriptionT<'_> {
        root::<ChromatogramDescriptionT>(&self.data).unwrap()
    }

    /// Read the trace type
    pub fn trace_type(&self) -> TraceType {
        self.view().trace_type().into()
    }

    /// The scan number the chromatogram starts at
    pub fn start_index(&self) -> usize {
        (self.view().start_index() as usize).saturating_sub(1)
    }

    /// The scan number the chromatogram ends at
    pub fn end_index(&self) -> usize {
        self.view().end_index() as usize
    }

    /// Access the time-intensity array pair
    pub fn data(&self) -> Option<ChromatogramData<'_>> {
        let view = self.view();
        if let Some(data_view) = view.data() {
            Some(ChromatogramData {
                time: data_view.time().unwrap(),
                intensity: data_view.intensity().unwrap(),
            })
        } else {
            None
        }
    }
}

/// Describes a scan acquisition.
///
/// Acts as a wrapper around [`AcquisitionT`] that translates
/// raw FlatBuffer encodings.
pub struct Acquisition<'a> {
    data: AcquisitionT<'a>,
}

impl<'a> Acquisition<'a> {
    pub fn new(data: AcquisitionT<'a>) -> Self {
        Self { data }
    }

    #[inline(always)]
    pub fn low_mz(&self) -> f64 {
        self.data.low_mz()
    }

    #[inline(always)]
    pub fn high_mz(&self) -> f64 {
        self.data.high_mz()
    }

    #[inline(always)]
    pub fn injection_time(&self) -> f32 {
        self.data.injection_time()
    }

    #[inline(always)]
    pub fn compensation_voltage(&self) -> Option<f32> {
        self.data.compensation_voltages()?.iter().next()
    }

    #[inline(always)]
    pub fn compensation_voltages(&self) -> Option<Vec<f32>> {
        self.data.compensation_voltages().map(|v| v.iter().collect())
    }

    #[inline(always)]
    pub fn mass_analyzer(&self) -> MassAnalyzer {
        self.data.mass_analyzer().0.into()
    }

    #[inline(always)]
    pub fn scan_event(&self) -> i32 {
        self.data.scan_event()
    }

    #[inline(always)]
    pub fn ionization_mode(&self) -> IonizationMode {
        self.data.ionization_mode().0.into()
    }

    #[inline(always)]
    pub fn resolution(&self) -> Option<f32> {
        self.data.resolution()
    }
}

/// A collection of time series information describing the instrument run
pub struct StatusLogCollection {
    data: RawVec<u8>,
}

impl StatusLogCollection {
    pub fn new(data: RawVec<u8>) -> Self {
        Self { data }
    }

    /// Check that the buffer is a valid `StatusLogCollectionT`
    pub fn check(&self) -> bool {
        root::<StatusLogCollectionT>(&self.data).is_ok()
    }

    /// View the underlying buffer as a `StatusLogCollectionT`
    pub fn view(&self) -> StatusLogCollectionT<'_> {
        root::<StatusLogCollectionT>(&self.data).unwrap()
    }

    pub fn str_logs(&self) -> impl Iterator<Item=StatusLog<'_, flatbuffers::ForwardsUOffset<&'_ str>>> {
        self.view().string_logs().into_iter().flatten().map(|log| {
            let name= log.name().map(|name| name.to_string()).unwrap_or_default();
            let time = log.times().unwrap_or_default();
            let values: Vector<'_, flatbuffers::ForwardsUOffset<&str>> = log.values().unwrap_or_default();
            StatusLog {
                name, times: time, values
            }
        })
    }

    pub fn int_logs(&self) -> impl Iterator<Item=StatusLog<'_, i64>> {
        self.view().int_logs().into_iter().flatten().map(|log| {
            let name= log.name().map(|name| name.to_string()).unwrap_or_default();
            let time = log.times().unwrap_or_default();
            let values = log.values().unwrap_or_default();
            StatusLog {
                name, times: time, values
            }
        })
    }

    pub fn float_logs(&self) -> impl Iterator<Item=StatusLog<'_, f64>> {
        self.view().float_logs().into_iter().flatten().map(|log| {
            let name= log.name().map(|name| name.to_string()).unwrap_or_default();
            let time = log.times().unwrap_or_default();
            let values = log.values().unwrap_or_default();
            StatusLog {
                name, times: time, values
            }
        })
    }

    pub fn bool_logs(&self) -> impl Iterator<Item=StatusLog<'_, bool>> {
        self.view().bool_logs().into_iter().flatten().map(|log| {
            let name= log.name().map(|name| name.to_string()).unwrap_or_default();
            let time = log.times().unwrap_or_default();
            let values = log.values().unwrap_or_default();
            StatusLog {
                name, times: time, values
            }
        })
    }
}

pub struct StatusLog<'a, T> {
    pub name: String,
    times: Vector<'a, f64>,
    values: Vector<'a, T>
}

impl<'a, T> StatusLog<'a, T> {
    pub fn new(name: String, time: Vector<'a, f64>, values: Vector<'a, T>) -> Self {
        Self { name, times: time, values }
    }

    pub fn raw_values(&self) -> &Vector<'_, T> {
        &self.values
    }

    pub fn times(&self) -> Cow<'_, [f64]> {
        let data = &self.times;
        #[cfg(target_endian = "big")]
        return Cow::Owned(data.iter().copied().collect());
        #[cfg(target_endian = "little")]
        return Cow::Borrowed(bytemuck::cast_slice(data.bytes()));
    }
}

impl<'a> StatusLog<'a, flatbuffers::ForwardsUOffset<&str>> {
    pub fn strings(&self) -> &Vector<'_, flatbuffers::ForwardsUOffset<&str>> {
        &self.values
    }

    pub fn iter_strings(&self) -> impl Iterator<Item=(f64, &str)> {
        self.times.iter().zip(
            self.strings().iter()
        )
    }
}

impl<'a> StatusLog<'a, bool> {
    pub fn flags(&self) -> &Vector<'_, bool> {
        &self.values
    }

    pub fn iter_flags(&self) -> impl Iterator<Item=(f64, bool)> + '_ {
        self.times.iter().zip(
            self.flags().iter()
        )
    }
}

impl<'a, T: bytemuck::Pod> StatusLog<'a, T> {
    pub fn values(&self) -> Cow<'a, [T]> {
        let data = &self.values;
        #[cfg(target_endian = "big")]
        return Cow::Owned(data.iter().copied().collect());
        #[cfg(target_endian = "little")]
        return Cow::Borrowed(bytemuck::cast_slice(data.bytes()));
    }

    pub fn iter(&self) -> impl Iterator<Item=(f64, T)> + '_ where for<'t> T: flatbuffers::Follow<'t, Inner=T> {
        self.times.iter().zip(self.values.iter())
    }
}

/// A wrapper around a .NET `RawFileReader` instance. It carries a reference to a
/// .NET runtime and a FFI pointer to access data through. The dotnet runtime is
/// controlled via locks and is expected to be thread-safe.
///
/// This object's lifetime controls a shared resource in the .NET runtime.
pub struct RawFileReader {
    /// The token controlling the `RawFileReader` this object references
    raw_file_reader: *mut c_void,
    /// A reference to the .NET runtime
    context: Arc<AssemblyDelegateLoader>,
    /// A cache for the number of spectra in the RAW file
    size: usize,
    include_signal: bool,
    centroid_spectra: bool,
    /// Resolve cleanup before opening so Drop never has to look up a delegate.
    close_fn: &'static ManagedFunction<extern "system" fn(*mut c_void)>,
    /// A FFI function pointer to get spectra through.
    vget: &'static ManagedFunction<extern "system" fn(*mut c_void, i32, i32, i32) -> RawVec<u8>>,
}

unsafe impl Send for RawFileReader {}

/// Synchronized access is controlled by .NET
unsafe impl Sync for RawFileReader {}

impl Drop for RawFileReader {
    fn drop(&mut self) {
        self.close()
    }
}

impl Debug for RawFileReader {
    fn fmt(&self, f: &mut std::fmt::Formatter<'_>) -> std::fmt::Result {
        f.debug_struct("RawFileReader")
            .field("raw_file_reader", &self.raw_file_reader)
            .field("context", &"?")
            .field("size", &self.size)
            .field("include_signal", &self.include_signal)
            .field("centroid_spectra", &self.centroid_spectra)
            .finish()
    }
}

impl RawFileReader {
    /// Open a ThermoFisher RAW file from a path. This may also create the .NET runtime
    /// if this is the first time it was called.
    pub fn open<P: Into<PathBuf>>(path: P) -> io::Result<Self> {
        let context = try_get_runtime().map_err(|e| match e {
            dotnetrawfilereader_sys::DotNetRuntimeCreationError::FailedToWriteDLLBundle(r) => {
                io::Error::new(io::ErrorKind::Other, r)
            }
            dotnetrawfilereader_sys::DotNetRuntimeCreationError::LoadHostfxrError(r) => {
                io::Error::new(io::ErrorKind::Other, r)
            }
            dotnetrawfilereader_sys::DotNetRuntimeCreationError::HostingError(r) => {
                io::Error::new(io::ErrorKind::Other, r)
            }
            dotnetrawfilereader_sys::DotNetRuntimeCreationError::IOError(r) => r,
        })?;
        let open_fn = try_export!(context, "Open", fn(*const u8, i32) -> *mut c_void)?;
        let close_fn = try_export!(context, "Close", fn(*mut c_void))?;
        let buffer_fn = try_export!(
            context,
            "SpectrumDescriptionForWithOptions",
            fn(*mut c_void, i32, i32, i32) -> RawVec<u8>
        )?;
        let path: PathBuf = path.into();
        let path = path.to_string_lossy().to_string();
        let raw_file_reader = open_fn(path.as_ptr(), path.len() as i32);
        if raw_file_reader.is_null() {
            return Err(io::Error::other("Managed reader initialization failed"));
        }

        let mut handle = Self {
            raw_file_reader,
            context,
            include_signal: true,
            centroid_spectra: false,
            size: 0,
            close_fn,
            vget: buffer_fn,
        };

        match &handle.status() {
            RawFileReaderError::Ok => {}
            RawFileReaderError::FileNotFound => {
                return Err(io::Error::new(io::ErrorKind::NotFound, "File not found"))
            }
            RawFileReaderError::InvalidFormat => {
                return Err(io::Error::new(
                    io::ErrorKind::InvalidData,
                    format!(
                        "File does not appear to be a valid RAW file. {}",
                        handle.error_message().unwrap_or_default()
                    ),
                ))
            }
            RawFileReaderError::Error | RawFileReaderError::HandleNotFound => {
                return Err(io::Error::new(
                    io::ErrorKind::Other,
                    format!(
                        "An unknown error occured {}",
                        handle.error_message().unwrap_or_default()
                    ),
                ))
            }
        }

        handle.size = handle._impl_len();

        Ok(handle)
    }

    /// Get the scan number of the first spectrum
    pub fn first_spectrum(&self) -> i32 {
        self.validate_impl();
        let index_fn = export!(self.context, "FirstSpectrum", fn(*mut c_void) -> i32);
        index_fn(self.raw_file_reader)
    }

    /// Get the scan number of the last spectrum
    pub fn last_spectrum(&self) -> i32 {
        let index_fn = export!(self.context, "LastSpectrum", fn(*mut c_void) -> i32);
        index_fn(self.raw_file_reader)
    }

    /// Get whether or not to retrieve the spectrum signal data when retrieving spectra
    pub fn get_signal_loading(&self) -> bool {
        self.include_signal
    }

    /// Set whether or not to retrieve the spectrum signal data when retrieving spectra
    pub fn set_signal_loading(&mut self, value: bool) {
        self.include_signal = value;
    }

    /// Get whether or not to centroid spectra if they were stored in profile mode
    pub fn get_centroid_spectra(&self) -> bool {
        self.centroid_spectra
    }

    /// Set whether or not to centroid spectra if they were stored in profile mode
    pub fn set_centroid_spectra(&mut self, value: bool) {
        self.centroid_spectra = value;
    }

    /// Get a [`InstrumentModel`] message describing the instrument configuration used
    /// to acquire the RAW file.
    pub fn instrument_model(&self) -> InstrumentModel {
        self.validate_impl();
        let instrument_fn = export!(
            self.context,
            "InstrumentModel",
            fn(*mut c_void) -> RawVec<u8>
        );
        let buf = instrument_fn(self.raw_file_reader);
        assert!(!buf.is_empty(), "Reader closed during metadata read");
        root::<InstrumentModelT>(&buf).unwrap();
        InstrumentModel::new(buf)
    }

    /// Retrieve descriptive metadata about the file and summary measures
    pub fn file_description(&self) -> FileDescription {
        self.validate_impl();
        let descr_fn = export!(
            self.context,
            "FileDescription",
            fn(*mut c_void) -> RawVec<u8>
        );
        let buf = descr_fn(self.raw_file_reader);
        assert!(!buf.is_empty(), "Reader closed during metadata read");
        root::<FileDescriptionT>(&buf).unwrap();
        FileDescription::new(buf)
    }

    /// Read the `index`-th instrument method.
    ///
    /// If no instrument method is found, the Thermo library returns an
    /// empty string. Instead, this returns `None`.
    pub fn instrument_method(&self, index: u8) -> Option<InstrumentMethod> {
        self.validate_impl();
        let descr_fn = export!(
            self.context,
            "InstrumentMethod",
            fn(*mut c_void, i32) -> RawVec<u8>
        );
        let buf = descr_fn(self.raw_file_reader, index as i32);
        if buf.is_empty() {
            return None;
        }
        root::<InstrumentMethodT>(&buf).unwrap();
        let method = InstrumentMethod::new(buf);
        if method.text().is_none() || method.text().is_some_and(|s| s.is_empty()) {
            None
        } else {
            Some(method)
        }
    }

    /// Get the number of instrument methods that are present in the file
    pub fn instrument_method_count(&self) -> usize {
        self.validate_impl();
        let descr_fn = export!(
            self.context,
            "InstrumentMethodCount",
            fn(*mut c_void) -> u32
        );
        let n = descr_fn(self.raw_file_reader);
        n as usize
    }

    /// Read the total ion current chromatogram spanning the entire MS run
    pub fn tic(&self) -> ChromatogramDescription {
        self.validate_impl();
        let descr_fn = export!(self.context, "GetTIC", fn(*mut c_void) -> RawVec<u8>);
        let buf = descr_fn(self.raw_file_reader);
        assert!(!buf.is_empty(), "Reader closed during metadata read");
        ChromatogramDescription::new(buf)
    }

    /// Read the base peak current chromatogram spanning the entire MS run
    pub fn bpc(&self) -> ChromatogramDescription {
        self.validate_impl();
        let descr_fn = export!(self.context, "GetBPC", fn(*mut c_void) -> RawVec<u8>);
        let buf = descr_fn(self.raw_file_reader);
        assert!(!buf.is_empty(), "Reader closed during metadata read");
        ChromatogramDescription::new(buf)
    }

    #[inline]
    fn validate_impl(&self) {
        if self.raw_file_reader.is_null() {
            panic!("Internal handle already closed.")
        }
    }

    fn _impl_len(&self) -> usize {
        self.validate_impl();
        let index_fn = export!(self.context, "SpectrumCount", fn(*mut c_void) -> i32);
        index_fn(self.raw_file_reader) as usize
    }

    #[inline]
    /// Get the number of spectra in the RAW file
    pub fn len(&self) -> usize {
        if self.size != 0 {
            self.size
        } else {
            self._impl_len()
        }
    }

    pub fn is_empty(&self) -> bool {
        self.len() == 0
    }

    /// Close the RAW file, releasing resources held by the .NET
    /// runtime. This places the object in an unusable state.
    ///
    /// This method is called on `drop`.
    fn close(&mut self) {
        if !self.raw_file_reader.is_null() {
            (self.close_fn)(self.raw_file_reader);
            self.raw_file_reader = ptr::null_mut();
        }
    }

    /// Get the spectrum at index `index`
    ///
    /// **Note**: The index of a spectrum is one less than its scan number
    pub fn get(&self, index: usize) -> Option<RawSpectrum> {
        if index >= self.len() {
            return None;
        }
        self.validate_impl();
        let buffer = (self.vget)(
            self.raw_file_reader,
            (index as i32) + 1,
            self.include_signal as i32,
            self.centroid_spectra as i32,
        );
        (!buffer.is_empty()).then(|| RawSpectrum::new(buffer))
    }

    /// Retrieve extra signal information like the baseline, charge and noise
    /// supplemental arrays for a spectrum.
    ///
    /// ## Note
    /// This method is experimental and may not work reliably.
    pub fn get_extended_spectrum_data(&self, index: usize, include_sampled_noise: bool) -> Option<ExtendedSpectrumData> {
        if index >= self.len() {
            return None;
        }
        self.validate_impl();

        let buffer_fn = export!(
            self.context,
            "AdvancedPacketDataFor",
            fn(*mut c_void, i32, i32) -> RawVec<u8>
        );

        let buff = buffer_fn(self.raw_file_reader, (index as i32) + 1, include_sampled_noise as i32);
        (!buff.is_empty()).then(|| ExtendedSpectrumData::new(buff))
    }

    /// Read spectrum signal data separately and explicitly without reading all related metadata
    pub fn get_spectrum_data(&self, index: usize, centroid_spectra: bool) -> Option<OwnedSpectrumData> {
        let mut mz_bytes: RawVec<u8> = RawVec::from_vec(Vec::new());
        let mut intensity_bytes: RawVec<u8> = RawVec::from_vec(Vec::new());
        if index >= self.len() {
            return None;
        }
        self.validate_impl();
        let buffer_fn = export!(
            self.context,
            "GetSpectrumDataIndirect",
            fn(*mut c_void, i32, i32, *mut RawVec<u8>, *mut RawVec<u8>) -> u32
        );
        let n = buffer_fn(self.raw_file_reader, (index as i32) + 1, centroid_spectra as i32, &mut mz_bytes, &mut intensity_bytes);
        if n == u32::MAX {
            return None;
        }
        Some(OwnedSpectrumData::new(mz_bytes, intensity_bytes, n as usize))
    }

    /// Get the trailer extra values for scan at `index`.
    ///
    /// The trailer extra values are key-value pairs whose exact meaning
    /// is under dependent upon the instrument and method used. All values
    /// are passed as strings which must be parsed into the appropriate Rust
    /// type to be useful.
    pub fn get_raw_trailers_for(&self, index: usize) -> Option<TrailerValues> {
        if index >= self.len() {
            return None;
        }
        self.validate_impl();

        let buffer_fn = export!(
            self.context,
            "GetRawTrailerValuesFor",
            fn(*mut c_void, i32) -> RawVec<u8>
        );

        let buff = buffer_fn(self.raw_file_reader, (index as i32) + 1);
        (!buff.is_empty()).then(|| TrailerValues::new(buff))
    }

    pub fn get_status_logs(&self) -> Option<StatusLogCollection> {
        self.validate_impl();

        let descr_fn = export!(self.context, "GetStatusLogs", fn(*mut c_void) -> RawVec<u8>);

        let buff = descr_fn(self.raw_file_reader);
        (!buff.is_empty()).then(|| StatusLogCollection::new(buff))
    }

    /// A utility for debugging, get a spectrum and access some of its fields, printing them
    /// to `STDOUT`
    pub fn describe(&self, index: usize) {
        if let Some(buf) = self.get(index) {
            let descr = buf.view();
            println!(
                "{}|{:?} -> {:?} | has data? {}",
                descr.index(),
                descr.polarity(),
                descr.precursors(),
                descr.data().is_some()
            );
            println!("Filter: {}", descr.filter_string().unwrap());
            let acq = descr.acquisition().unwrap();
            println!(
                "{:?} {:?} {}-{}",
                acq.mass_analyzer(),
                acq.ionization_mode(),
                acq.low_mz(),
                acq.high_mz()
            );
            if let Some(dat) = descr.data() {
                let intens_opt = dat.intensity();
                let intens = intens_opt.as_ref().unwrap();
                let val = intens.iter().max_by(|a, b| a.total_cmp(b)).unwrap();
                println!(
                    "Received {} data points, base peak intensity {}",
                    intens.len(),
                    val
                );
            }
        } else {
            println!("Spectrum at {index}/{} not found", self.len())
        }
    }

    /// Create an iterator over the RAW file, reading successive spectra
    pub fn iter(&self) -> RawFileReaderIter<'_> {
        RawFileReaderIter::new(self)
    }

    /// Retrieve the status of the .NET `RawFileReader`
    pub fn status(&self) -> RawFileReaderError {
        self.validate_impl();
        let status_fn = export!(self.context, "Status", fn(*mut c_void) -> u32);
        let code = status_fn(self.raw_file_reader);
        code.into()
    }

    /// Retrieve the "file error" status message. This message may
    /// or may not be meaningful depending upon what went wrong.
    pub fn error_message(&self) -> Option<String> {
        self.validate_impl();
        let status_fn = export!(
            self.context,
            "GetErrorMessageFor",
            fn(*mut c_void) -> RawVec<u8>
        );
        let result = status_fn(self.raw_file_reader);
        if result.len() == 0 || result.len() == 1 && result[0] == 0 {
            return None;
        }
        let message =
            String::from_utf8(result.to_vec()).expect("Failed to decode message, invalid UTF8");
        Some(message)
    }
}

/// Iterator for [`RawFileReader`]
#[derive(Debug)]
pub struct RawFileReaderIter<'a> {
    handle: &'a RawFileReader,
    index: usize,
    size: usize,
}

unsafe impl<'a> Send for RawFileReaderIter<'a> {}

impl<'a> RawFileReaderIter<'a> {
    fn new(handle: &'a RawFileReader) -> Self {
        let size = handle.len();
        Self {
            handle,
            index: 0,
            size,
        }
    }
}

impl<'a> Iterator for RawFileReaderIter<'a> {
    type Item = RawSpectrum;

    fn next(&mut self) -> Option<Self::Item> {
        if self.index < self.size {
            let buffer = self.handle.get(self.index);
            self.index += 1;
            buffer
        } else {
            None
        }
    }
}


/// IntoIterator for [`RawFileReader`]
#[derive(Debug)]
pub struct RawFileReaderIntoIter {
    handle: RawFileReader,
    index: usize,
    size: usize,
}

impl RawFileReaderIntoIter {
    fn new(handle: RawFileReader) -> Self {
        let size = handle.len();
        Self {
            handle,
            index: 0,
            size,
        }
    }
}

impl Iterator for RawFileReaderIntoIter {
    type Item = RawSpectrum;

    fn next(&mut self) -> Option<Self::Item> {
        if self.index < self.size {
            let buffer = self.handle.get(self.index);
            self.index += 1;
            buffer
        } else {
            None
        }
    }
}

impl IntoIterator for RawFileReader {
    type Item = RawSpectrum;

    type IntoIter = RawFileReaderIntoIter;

    fn into_iter(self) -> Self::IntoIter {
        RawFileReaderIntoIter::new(self)
    }
}

impl<'a> IntoIterator for &'a RawFileReader {
    type Item = RawSpectrum;

    type IntoIter = RawFileReaderIter<'a>;

    fn into_iter(self) -> Self::IntoIter {
        self.iter()
    }
}

impl<'a> FusedIterator for RawFileReaderIter<'a> {}

impl<'a> ExactSizeIterator for RawFileReaderIter<'a> {
    fn len(&self) -> usize {
        self.size
    }
}

impl FusedIterator for RawFileReaderIntoIter {}

impl ExactSizeIterator for RawFileReaderIntoIter {
    fn len(&self) -> usize {
        self.size
    }
}


/// A mass tolerance for chromatogram extraction or scan averaging, passed to
/// CommonCore as `MassOptions`.
#[derive(Debug, Clone, Copy, PartialEq)]
pub enum MassTolerance {
    /// Parts per million of the target m/z
    Ppm(f64),
    /// Milli-mass units (0.001 Da)
    Mmu(f64),
    /// Daltons (CommonCore's `amu`)
    Da(f64),
}

impl MassTolerance {
    fn encode(&self) -> (f64, ToleranceUnitsT) {
        match *self {
            Self::Ppm(value) => (value, ToleranceUnitsT::Ppm),
            Self::Mmu(value) => (value, ToleranceUnitsT::Mmu),
            Self::Da(value) => (value, ToleranceUnitsT::Amu),
        }
    }
}

/// One trace of a [`ChromatogramRequest`].
#[derive(Debug, Clone, PartialEq)]
pub struct ChromatogramTrace {
    /// The kind of trace. Only mass spectrometer traces ([`TraceType::MassRange`]
    /// through [`TraceType::PrecursorMass`]) are accepted.
    pub trace_type: TraceType,
    /// A Thermo scan filter such as `"FTMS - p ESI Full ms"`. `None` uses every scan.
    pub filter: Option<String>,
    /// The `(low, high)` m/z ranges a [`TraceType::MassRange`] trace sums.
    pub mass_ranges: Vec<(f64, f64)>,
}

impl ChromatogramTrace {
    /// A total ion current trace over the scans matching `filter`
    pub fn tic(filter: Option<&str>) -> Self {
        Self {
            trace_type: TraceType::TIC,
            filter: filter.map(String::from),
            mass_ranges: Vec::new(),
        }
    }

    /// A base peak trace over the scans matching `filter`
    pub fn base_peak(filter: Option<&str>) -> Self {
        Self {
            trace_type: TraceType::BasePeak,
            filter: filter.map(String::from),
            mass_ranges: Vec::new(),
        }
    }

    /// A trace of the signal between `low` and `high` m/z, widened by the request's tolerance
    pub fn mass_range(low: f64, high: f64, filter: Option<&str>) -> Self {
        Self {
            trace_type: TraceType::MassRange,
            filter: filter.map(String::from),
            mass_ranges: vec![(low, high)],
        }
    }

    /// An extracted ion chromatogram at `mz`: the range `mz..=mz`, widened by the
    /// request's tolerance
    pub fn xic(mz: f64, filter: Option<&str>) -> Self {
        Self::mass_range(mz, mz, filter)
    }
}

/// A request for several chromatograms built in one pass over the scans, using
/// CommonCore's `GetChromatogramData`.
#[derive(Debug, Clone, PartialEq)]
pub struct ChromatogramRequest {
    /// The traces to build, returned in this order
    pub traces: Vec<ChromatogramTrace>,
    /// The first and last scan numbers (1-based, inclusive). `None` covers the whole file.
    pub scan_range: Option<(i32, i32)>,
    /// The tolerance that widens each mass range. `None` uses the file's default.
    pub tolerance: Option<MassTolerance>,
    /// Whether lock mass (reference) and exception peaks count towards the traces.
    /// Defaults to `true`, as for spectra read through [`RawFileReader`].
    pub include_reference_peaks: bool,
}

impl ChromatogramRequest {
    pub fn new(traces: Vec<ChromatogramTrace>) -> Self {
        Self {
            traces,
            scan_range: None,
            tolerance: None,
            include_reference_peaks: true,
        }
    }

    pub fn with_scan_range(mut self, first_scan: i32, last_scan: i32) -> Self {
        self.scan_range = Some((first_scan, last_scan));
        self
    }

    pub fn with_tolerance(mut self, tolerance: MassTolerance) -> Self {
        self.tolerance = Some(tolerance);
        self
    }

    pub fn with_reference_peaks(mut self, include: bool) -> Self {
        self.include_reference_peaks = include;
        self
    }

    fn encode(&self) -> Vec<u8> {
        let mut builder = flatbuffers::FlatBufferBuilder::with_capacity(256 + 64 * self.traces.len());
        let traces: Vec<_> = self
            .traces
            .iter()
            .map(|trace| {
                let filter = trace.filter.as_deref().map(|f| builder.create_string(f));
                let ranges: Vec<MassRangeT> = trace
                    .mass_ranges
                    .iter()
                    .map(|&(low, high)| MassRangeT::new(low, high))
                    .collect();
                let mass_ranges = builder.create_vector(&ranges);
                ChromatogramTraceRequestT::create(
                    &mut builder,
                    &ChromatogramTraceRequestTArgs {
                        trace_type: TraceTypeT(trace.trace_type as i16),
                        filter,
                        mass_ranges: Some(mass_ranges),
                    },
                )
            })
            .collect();
        let traces = builder.create_vector(&traces);
        let (first, last) = self.scan_range.unwrap_or((0, 0));
        let (tolerance, tolerance_units) = match self.tolerance.map(|t| t.encode()) {
            Some((value, units)) => (Some(value), units),
            None => (None, ToleranceUnitsT::Ppm),
        };
        let request = ChromatogramRequestT::create(
            &mut builder,
            &ChromatogramRequestTArgs {
                traces: Some(traces),
                start_scan: first,
                end_scan: last,
                tolerance,
                tolerance_units,
                include_reference_peaks: self.include_reference_peaks,
            },
        );
        builder.finish(request, None);
        builder.finished_data().to_vec()
    }
}

/// The chromatograms built for a [`ChromatogramRequest`], one per requested trace.
pub struct Chromatograms {
    data: RawVec<u8>,
}

impl Chromatograms {
    /// View the underlying buffer as a `ChromatogramCollectionT`
    pub fn view(&self) -> ChromatogramCollectionT<'_> {
        root::<ChromatogramCollectionT>(&self.data).unwrap()
    }

    pub fn len(&self) -> usize {
        self.view().chromatograms().map(|c| c.len()).unwrap_or_default()
    }

    pub fn is_empty(&self) -> bool {
        self.len() == 0
    }

    /// The chromatogram for the `index`-th requested trace
    pub fn get(&self, index: usize) -> Option<Chromatogram<'_>> {
        let chromatograms = self.view().chromatograms()?;
        (index < chromatograms.len()).then(|| Chromatogram {
            view: chromatograms.get(index),
        })
    }

    pub fn iter(&self) -> impl ExactSizeIterator<Item = Chromatogram<'_>> + '_ {
        (0..self.len()).map(|i| self.get(i).unwrap())
    }
}

/// One trace of [`Chromatograms`]: scan numbers, times in minutes and intensities.
pub struct Chromatogram<'a> {
    view: ChromatogramDescriptionT<'a>,
}

impl<'a> Chromatogram<'a> {
    /// The raw FlatBuffer table
    pub fn view(&self) -> ChromatogramDescriptionT<'a> {
        self.view
    }

    pub fn trace_type(&self) -> TraceType {
        self.view.trace_type().into()
    }

    /// The time-intensity array pair
    pub fn data(&self) -> ChromatogramData<'a> {
        let data = self.view.data().unwrap();
        ChromatogramData {
            time: data.time().unwrap(),
            intensity: data.intensity().unwrap(),
        }
    }

    /// The scan number of each point
    pub fn scans(&self) -> Cow<'a, [i32]> {
        let scans = self.view.data().unwrap().scans().unwrap();
        #[cfg(target_endian = "big")]
        return Cow::Owned(scans.iter().collect());
        #[cfg(target_endian = "little")]
        Cow::Borrowed(bytemuck::cast_slice(scans.bytes()))
    }

    /// The retention time of each point, in minutes
    pub fn time(&self) -> Cow<'a, [f64]> {
        self.data().time()
    }

    /// The intensity of each point. CommonCore computes these as `f64`; they are
    /// stored as `f32`.
    pub fn intensity(&self) -> Cow<'a, [f32]> {
        self.data().intensity()
    }

    pub fn len(&self) -> usize {
        self.data().len()
    }

    pub fn is_empty(&self) -> bool {
        self.len() == 0
    }
}

impl RawFileReader {
    /// Build several chromatograms (TIC, base peak or mass range traces, each with an
    /// optional scan filter) in one call, using CommonCore's `GetChromatogramData`.
    ///
    /// Returns an error, rather than empty traces, for an invalid filter, a scan range
    /// outside the file, a non-MS trace type, or a mass range trace without ranges.
    pub fn chromatograms(&self, request: &ChromatogramRequest) -> io::Result<Chromatograms> {
        self.validate_impl();
        let request = request.encode();
        let chromatogram_fn = export!(
            self.context,
            "GetChromatograms",
            fn(*mut c_void, *const u8, i32) -> RawVec<u8>
        );
        let buf = chromatogram_fn(self.raw_file_reader, request.as_ptr(), request.len() as i32);
        if buf.is_empty() {
            return Err(io::Error::other("Reader closed during chromatogram read"));
        }
        let collection = root::<ChromatogramCollectionT>(&buf)
            .map_err(|e| io::Error::new(io::ErrorKind::InvalidData, e))?;
        if let Some(error) = collection.error() {
            return Err(io::Error::new(io::ErrorKind::InvalidInput, error.to_string()));
        }
        Ok(Chromatograms { data: buf })
    }
}

/// Which scans an [`AverageRequest`] combines.
#[derive(Debug, Clone, PartialEq)]
pub enum ScanSelection {
    /// These scan numbers (1-based), with CommonCore's `AverageScans`. They must all be
    /// the same kind of scan (MS order, analyzer, polarity, profile or centroid).
    Scans(Vec<i32>),
    /// The scans between these scan numbers (1-based, inclusive) that match the
    /// filter, with CommonCore's `AverageScansInScanRange`
    ScanRange(i32, i32),
    /// The scans between these retention times (minutes) that match the filter,
    /// with CommonCore's `AverageScansInTimeRange`
    TimeRange(f64, f64),
}

/// A request to average scans with CommonCore's scan averaging.
#[derive(Debug, Clone, PartialEq)]
pub struct AverageRequest {
    pub selection: ScanSelection,
    /// The scan filter that scans in a range must match, such as `"FTMS - p ESI Full ms"`.
    /// `None` uses the filter of the first scan in the range. Not allowed with
    /// [`ScanSelection::Scans`].
    pub filter: Option<String>,
    /// The tolerance for merging peaks. `None` uses the file's default.
    pub tolerance: Option<MassTolerance>,
    /// Whether lock mass (reference) and exception peaks are averaged too.
    /// Defaults to `true`, as for spectra read through [`RawFileReader`].
    pub include_reference_peaks: bool,
}

impl AverageRequest {
    pub fn new(selection: ScanSelection) -> Self {
        Self {
            selection,
            filter: None,
            tolerance: None,
            include_reference_peaks: true,
        }
    }

    /// Average these scan numbers (1-based)
    pub fn scans(scans: Vec<i32>) -> Self {
        Self::new(ScanSelection::Scans(scans))
    }

    /// Average the scans between these scan numbers (1-based, inclusive) that match the filter
    pub fn scan_range(first_scan: i32, last_scan: i32) -> Self {
        Self::new(ScanSelection::ScanRange(first_scan, last_scan))
    }

    /// Average the scans between these retention times, in minutes, that match the filter
    pub fn time_range(start: f64, end: f64) -> Self {
        Self::new(ScanSelection::TimeRange(start, end))
    }

    pub fn with_filter(mut self, filter: &str) -> Self {
        self.filter = Some(filter.to_string());
        self
    }

    pub fn with_tolerance(mut self, tolerance: MassTolerance) -> Self {
        self.tolerance = Some(tolerance);
        self
    }

    pub fn with_reference_peaks(mut self, include: bool) -> Self {
        self.include_reference_peaks = include;
        self
    }

    fn encode(&self) -> io::Result<Vec<u8>> {
        let mut builder = flatbuffers::FlatBufferBuilder::with_capacity(256);
        let filter = self.filter.as_deref().map(|f| builder.create_string(f));
        let (tolerance, tolerance_units) = match self.tolerance.map(|t| t.encode()) {
            Some((value, units)) => (Some(value), units),
            None => (None, ToleranceUnitsT::Ppm),
        };
        let mut args = AverageRequestTArgs {
            filter,
            tolerance,
            tolerance_units,
            include_reference_peaks: self.include_reference_peaks,
            ..Default::default()
        };
        match &self.selection {
            ScanSelection::Scans(scans) => {
                if scans.is_empty() {
                    return Err(io::Error::new(io::ErrorKind::InvalidInput, "No scans to average"));
                }
                args.scans = Some(builder.create_vector(scans));
            }
            ScanSelection::ScanRange(first, last) => {
                if *first == 0 || *last == 0 {
                    return Err(io::Error::new(
                        io::ErrorKind::InvalidInput,
                        "Scan numbers start at 1",
                    ));
                }
                args.start_scan = *first;
                args.end_scan = *last;
            }
            ScanSelection::TimeRange(start, end) => {
                args.start_time = Some(*start);
                args.end_time = Some(*end);
            }
        }
        let request = AverageRequestT::create(&mut builder, &args);
        builder.finish(request, None);
        Ok(builder.finished_data().to_vec())
    }
}

/// The buffers the `AverageSpectra` export fills, laid out as its C# `AverageOutputs`
#[repr(C)]
struct AverageOutputs {
    spectrum: RawVec<u8>,
    centroids: RawVec<u8>,
    extended: RawVec<u8>,
    scans_combined: i32,
}

/// The result of CommonCore's scan averaging.
///
/// The spectra are the same types [`RawFileReader::get`] and
/// [`RawFileReader::get_extended_spectrum_data`] return for a single scan. Their index,
/// time and filter string are those CommonCore reports for the average.
pub struct AveragedSpectrum {
    /// The averaged spectrum (CommonCore's `SegmentedScan`): profile when the averaged
    /// scans are profile, centroid otherwise
    pub spectrum: RawSpectrum,
    /// The averaged centroid stream (CommonCore's `CentroidScan`), when the scans have one
    pub centroids: Option<RawSpectrum>,
    /// Noise, baseline, charge and resolution for each of `centroids`
    pub extended: Option<ExtendedSpectrumData>,
    /// How many scans CommonCore combined (1 when a single scan matched)
    pub scans_combined: usize,
}

impl Debug for AveragedSpectrum {
    fn fmt(&self, f: &mut std::fmt::Formatter<'_>) -> std::fmt::Result {
        f.debug_struct("AveragedSpectrum")
            .field("spectrum", &self.spectrum)
            .field("centroids", &self.centroids)
            .field("extended", &self.extended.is_some())
            .field("scans_combined", &self.scans_combined)
            .finish()
    }
}

impl RawFileReader {
    /// Average scans with Thermo's own scan averaging (CommonCore's `AverageScans`,
    /// `AverageScansInScanRange` and `AverageScansInTimeRange`), the averaging Xcalibur
    /// and FreeStyle use. This is not an average computed in Rust: CommonCore merges
    /// peaks within the tolerance and, for FT profile data, averages the profiles and
    /// centroids the result.
    ///
    /// Returns an error for an invalid filter, scans or ranges outside the file, an
    /// empty range, or a selection that matches no scans.
    pub fn average_spectra(&self, request: &AverageRequest) -> io::Result<AveragedSpectrum> {
        self.validate_impl();
        let request = request.encode()?;
        let average_fn = export!(
            self.context,
            "AverageSpectra",
            fn(*mut c_void, *const u8, i32, *mut AverageOutputs) -> RawVec<u8>
        );
        let mut outputs = AverageOutputs {
            spectrum: RawVec::from_vec(Vec::new()),
            centroids: RawVec::from_vec(Vec::new()),
            extended: RawVec::from_vec(Vec::new()),
            scans_combined: 0,
        };
        let error = average_fn(
            self.raw_file_reader,
            request.as_ptr(),
            request.len() as i32,
            &mut outputs,
        );
        let AverageOutputs {
            spectrum,
            centroids,
            extended,
            scans_combined,
        } = outputs;
        if !error.is_empty() {
            return Err(io::Error::new(
                io::ErrorKind::InvalidInput,
                String::from_utf8_lossy(&error).into_owned(),
            ));
        }
        if spectrum.is_empty() {
            return Err(io::Error::other("Reader closed during scan averaging"));
        }
        let spectrum = RawSpectrum::new(spectrum);
        if !spectrum.check() {
            return Err(io::Error::new(io::ErrorKind::InvalidData, "Invalid averaged spectrum"));
        }
        let centroids = (!centroids.is_empty()).then(|| RawSpectrum::new(centroids));
        let extended = (!extended.is_empty()).then(|| ExtendedSpectrumData::new(extended));
        Ok(AveragedSpectrum {
            spectrum,
            centroids,
            extended,
            scans_combined: scans_combined as usize,
        })
    }
}

/// An entry of the instrument's error log
#[derive(Debug, Clone, PartialEq)]
pub struct ErrorLogEntry {
    /// The retention time of the entry, in minutes
    pub time: f64,
    pub message: String,
}

impl RawFileReader {
    /// The number of tune data records in the file
    pub fn tune_data_count(&self) -> usize {
        self.validate_impl();
        let count_fn = export!(self.context, "GetTuneDataCount", fn(*mut c_void) -> i32);
        count_fn(self.raw_file_reader).max(0) as usize
    }

    /// The `index`-th tune data record, describing how the instrument was tuned, as
    /// label/value pairs. Labels are as stored, so section headers and trailing colons
    /// are kept. `None` when `index` is out of range.
    pub fn tune_data(&self, index: usize) -> Option<TrailerValues> {
        self.validate_impl();
        let tune_fn = export!(self.context, "GetTuneData", fn(*mut c_void, i32) -> RawVec<u8>);
        let buf = tune_fn(self.raw_file_reader, i32::try_from(index).ok()?);
        (!buf.is_empty() && root::<TrailerValuesT>(&buf).is_ok()).then(|| TrailerValues::new(buf))
    }

    /// The instrument's error log: the messages it recorded during the run
    pub fn error_log(&self) -> io::Result<Vec<ErrorLogEntry>> {
        self.validate_impl();
        let log_fn = export!(self.context, "GetErrorLog", fn(*mut c_void) -> RawVec<u8>);
        let buf = log_fn(self.raw_file_reader);
        if buf.is_empty() {
            return Err(io::Error::other("Failed to read the error log"));
        }
        let log = root::<ErrorLogT>(&buf).map_err(|e| io::Error::new(io::ErrorKind::InvalidData, e))?;
        Ok(log
            .entries()
            .map(|entries| {
                entries
                    .iter()
                    .map(|entry| ErrorLogEntry {
                        time: entry.time(),
                        message: entry.message().unwrap_or_default().to_string(),
                    })
                    .collect()
            })
            .unwrap_or_default())
    }

    /// Every field of the sample information as label/value pairs: those
    /// [`FileDescription`] carries and also `SampleType`, `Barcode`, `BarcodeStatus`,
    /// `CalibrationLevel`, `CalibrationFile`, `InstrumentMethodFile`,
    /// `ProcessingMethodFile`, `RawFileName`, `Path`, `RowNumber`, `InjectionVolume`,
    /// `SampleVolume`, `SampleWeight`, `DilutionFactor`, `IstdAmount` and each user text
    /// column as `UserText[i]`. Numbers are formatted in the invariant culture.
    pub fn sample_information(&self) -> io::Result<TrailerValues> {
        self.validate_impl();
        let info_fn = export!(self.context, "GetSampleInformation", fn(*mut c_void) -> RawVec<u8>);
        let buf = info_fn(self.raw_file_reader);
        if buf.is_empty() || root::<TrailerValuesT>(&buf).is_err() {
            return Err(io::Error::other("Failed to read the sample information"));
        }
        Ok(TrailerValues::new(buf))
    }
}

#[cfg(test)]
mod test {
    use std::io;

    use super::*;

    #[test]
    fn test_read() -> io::Result<()> {
        let handle = RawFileReader::open("../tests/data/small.RAW")?;

        assert_eq!(handle.len(), 48);
        let buf = handle.get(5).unwrap();
        let descr = buf.view();
        assert_eq!(descr.index(), 5);

        assert_eq!(buf.mode(), SpectrumMode::Centroid);
        let dat = handle.get_spectrum_data(5, false).unwrap();
        assert_eq!(dat.len(), 650);
        let dat = handle.get_spectrum_data(5, true).unwrap();
        assert_eq!(dat.len(), buf.data().unwrap().len());

        let buf = handle.get(1).unwrap();
        assert_eq!(buf.mode(), SpectrumMode::Profile);
        let dat = handle.get_spectrum_data(1, false).unwrap();
        assert_eq!(dat.len(), 19800);
        let dat = handle.get_spectrum_data(1, true).unwrap();
        assert_eq!(dat.len(), 0);
        Ok(())
    }

    #[test]
    fn test_read_trailers() -> io::Result<()> {
        let handle = RawFileReader::open("../tests/data/small.RAW")?;

        assert_eq!(handle.len(), 48);

        let trailers = handle.get_raw_trailers_for(5).unwrap();
        assert!(trailers.iter().all(|kv| !kv.label.ends_with(':')));
        assert_eq!(trailers.len(), 26);

        Ok(())
    }

    #[test]
    fn test_read_512kb() -> io::Result<()> {
        let handle = RawFileReader::open("../tests/data/small.RAW")?;

        assert_eq!(handle.len(), 48);
        let buf = handle.get(1).unwrap();
        let descr = buf.view();
        assert_eq!(descr.index(), 1);

        Ok(())
    }

    #[test]
    fn test_iter() -> io::Result<()> {
        let handle = RawFileReader::open("../tests/data/small.RAW")?;

        let (m1, mn) =
            handle
                .iter()
                .map(|s| s.view().ms_level())
                .fold((0, 0), |(m1, mn), level| {
                    if level > 1 {
                        (m1, mn + 1)
                    } else {
                        (m1 + 1, mn)
                    }
                });

        assert_eq!(m1 + mn, 48);
        assert_eq!(m1, 14);
        assert_eq!(mn, 34);
        Ok(())
    }

    #[test]
    fn test_tic() -> io::Result<()> {
        let handle = RawFileReader::open("../tests/data/small.RAW")?;
        let tic = handle.tic();
        assert_eq!(tic.trace_type(), TraceType::TIC);
        assert_eq!(tic.start_index(), 0);
        assert_eq!(tic.end_index(), 48);
        let data = tic.data().unwrap();
        assert_eq!(data.time().len(), 48);
        assert_eq!(data.intensity().len(), 48);
        let expected = 196618480.0f32;
        let total = data.intensity().iter().sum::<f32>();
        assert!(
            (expected - total).abs() < 1e-3,
            "sum = {total}, expected {expected} ({})",
            (expected - total).abs()
        );
        Ok(())
    }

    #[test]
    fn test_bpc() -> io::Result<()> {
        let handle = RawFileReader::open("../tests/data/small.RAW")?;
        let bpc = handle.bpc();
        assert_eq!(bpc.trace_type(), TraceType::BasePeak);
        assert_eq!(bpc.start_index(), 0);
        assert_eq!(bpc.end_index(), 48);
        let data = bpc.data().unwrap();
        assert_eq!(data.time().len(), 48);
        assert_eq!(data.intensity().len(), 48);
        let expected = 16132207.0f32;
        let total = data.intensity().iter().sum::<f32>();
        assert!(
            (expected - total).abs() < 1e-3,
            "sum = {total}, expected {expected} ({})",
            (expected - total).abs()
        );
        Ok(())
    }

    #[test]
    fn test_instrument_model() -> io::Result<()> {
        let handle = RawFileReader::open("../tests/data/small.RAW")?;
        let model = handle.instrument_model();

        assert_eq!(model.model(), Some("LTQ FT"));

        Ok(())
    }

    #[test]
    fn test_file_description() -> io::Result<()> {
        let handle = RawFileReader::open("../tests/data/small.RAW")?;
        let fd = handle.file_description();
        assert_eq!(fd.sample_id(), Some("1"));
        assert_eq!(fd.source_file(), Some("../tests/data/small.RAW"));
        let counts = fd.spectra_per_ms_level().unwrap();
        assert_eq!(counts.get(0), 14);
        assert_eq!(counts.get(1), 34);
        Ok(())
    }

    #[test]
    fn test_parent_index() -> io::Result<()> {
        let handle = RawFileReader::open("../tests/data/small.RAW")?;
        let spec = handle.get(0).unwrap();
        assert!(spec.precursor().is_none());
        let spec = handle.get(2).unwrap();
        assert!(spec.precursor().is_some());
        let prec = spec.precursor().unwrap();
        assert_eq!(prec.parent_index(), 1);
        Ok(())
    }

    #[test]
    fn test_open_unicode_filename() -> io::Result<()> {
        let handle = RawFileReader::open("../tests/data/small_µ.RAW")?;
        let fd = handle.file_description();
        assert_eq!(fd.sample_id(), Some("1"));
        assert_eq!(fd.source_file(), Some("../tests/data/small_µ.RAW"));
        let counts = fd.spectra_per_ms_level().unwrap();
        assert_eq!(counts.get(0), 14);
        assert_eq!(counts.get(1), 34);
        Ok(())
    }

    #[test]
    fn test_isolation_width() -> io::Result<()> {
        let handle = RawFileReader::open("../tests/data/small.RAW")?;
        let spec = handle.get(2).unwrap();
        let prec= spec.precursor().unwrap();
        let iw = prec.isolation_window().unwrap();
        let width = iw.upper() - iw.lower();
        let e = width - 2.0;
        assert!(e.abs() < 1e-3, "width {e} > 1e-3");
        let e = iw.target() - prec.mz();
        assert!(e.abs() < 1e-3, "target {e} > 1e-3");
        Ok(())
    }

    #[test]
    fn test_fail_gracefully_opening_non_raw_file() {
        assert!(RawFileReader::open("../test/data/small.mgf").is_err())
    }

    #[test]
    fn test_status_logs() -> io::Result<()> {
        let handle = RawFileReader::open("../tests/data/small.RAW")?;
        let logs = handle.get_status_logs().unwrap();
        assert!(logs.check());
        let view = logs.view();

        let float_stats = view.float_logs().unwrap();
        for stat_log in float_stats.iter() {
            let times = stat_log.times().unwrap();
            let vals = stat_log.values().unwrap();
            // eprintln!("{} {} {:?} {:?}", stat_log.name().unwrap(), times.len(), times.get(0), times.iter().last());
            assert!(times.len() > 0);
            assert_eq!(times.len(), vals.len());
        }

        let str_stats = view.string_logs().unwrap();
        for stat_log in str_stats.iter() {
            let times = stat_log.times().unwrap();
            let vals = stat_log.values().unwrap();
            // eprintln!("{} {} {:?} {:?}", stat_log.name().unwrap(), times.len(), vals.get(0), vals.iter().last());
            assert!(times.len() > 0);
            assert_eq!(times.len(), vals.len());
        }
        Ok(())
    }

    #[test]
    fn test_indirect_load() -> io::Result<()> {
        let mut handle = RawFileReader::open("../tests/data/small.RAW")?;
        for i in  0..handle.len() {
            let desc = handle.get(i).unwrap();
            let s1 = desc.data().unwrap();
            let s2 = handle.get_spectrum_data(i, handle.get_centroid_spectra()).unwrap();
            assert_eq!(s1.len(), s2.len());
            for (a, b) in s1.mz().iter().zip(s2.mz().iter()) {
                assert_eq!(a, b);
            }
            for (a, b) in s1.intensity().iter().zip(s2.intensity().iter()) {
                assert_eq!(a, b);
            }
        }
        handle.set_centroid_spectra(true);
        for i in  0..handle.len() {
            let desc = handle.get(i).unwrap();
            let s1 = desc.data().unwrap();
            let s2 = handle.get_spectrum_data(i, handle.get_centroid_spectra()).unwrap();
            assert_eq!(s1.len(), s2.len());
            for (a, b) in s1.mz().iter().zip(s2.mz().iter()) {
                assert_eq!(a, b);
            }
            for (a, b) in s1.intensity().iter().zip(s2.intensity().iter()) {
                assert_eq!(a, b);
            }
        }
        Ok(())
    }
}

#[test]
fn missing_export_reports_its_name() {
    let context = try_get_runtime().unwrap();
    for _ in 0..2 {
        let missing = try_export!(context, "MissingTestExport", fn());
        assert!(
            missing
                .err()
                .unwrap()
                .to_string()
                .contains("MissingTestExport")
        );
    }
}
