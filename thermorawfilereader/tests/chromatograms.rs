use std::io;

use thermorawfilereader::{
    ChromatogramRequest, ChromatogramTrace, MassTolerance, RawFileReader, TraceType,
};

const FIXTURE: &str = "../tests/data/small.RAW";

fn ms1_filter(reader: &RawFileReader) -> String {
    let spectrum = reader.iter().find(|s| s.ms_level() == 1).unwrap();
    spectrum.filter_string().unwrap().to_string()
}

#[test]
fn unfiltered_tic_matches_summary_trace() -> io::Result<()> {
    let reader = RawFileReader::open(FIXTURE)?;
    let request = ChromatogramRequest::new(vec![
        ChromatogramTrace::tic(None),
        ChromatogramTrace::base_peak(None),
    ]);
    let chromatograms = reader.chromatograms(&request)?;
    assert_eq!(chromatograms.len(), 2);
    for (chromatogram, summary) in chromatograms.iter().zip([reader.tic(), reader.bpc()]) {
        let summary = summary.data().unwrap();
        assert_eq!(chromatogram.time(), summary.time());
        assert_eq!(chromatogram.intensity(), summary.intensity());
        let scans: Vec<i32> = (1..=reader.len() as i32).collect();
        assert_eq!(chromatogram.scans().as_ref(), scans.as_slice());
    }
    assert_eq!(chromatograms.get(0).unwrap().trace_type(), TraceType::TIC);
    assert_eq!(chromatograms.get(1).unwrap().trace_type(), TraceType::BasePeak);
    Ok(())
}

#[test]
fn filter_selects_matching_scans() -> io::Result<()> {
    let reader = RawFileReader::open(FIXTURE)?;
    let filter = ms1_filter(&reader);
    let request = ChromatogramRequest::new(vec![ChromatogramTrace::tic(Some(&filter))]);
    let chromatograms = reader.chromatograms(&request)?;
    let tic = chromatograms.get(0).unwrap();
    let expected: Vec<i32> = reader
        .iter()
        .filter(|s| s.filter_string() == Some(filter.as_str()))
        .map(|s| s.index() as i32 + 1)
        .collect();
    assert!(!expected.is_empty() && expected.len() < reader.len());
    assert_eq!(tic.scans().as_ref(), expected.as_slice());
    assert_eq!(tic.time().len(), expected.len());
    Ok(())
}

#[test]
fn xic_follows_the_target_ion() -> io::Result<()> {
    let mut reader = RawFileReader::open(FIXTURE)?;
    reader.set_centroid_spectra(true);
    let filter = ms1_filter(&reader);
    let first = reader.iter().find(|s| s.ms_level() == 1).unwrap();
    let data = first.data().unwrap();
    let (mz, _) = data
        .iter()
        .max_by(|a, b| a.1.total_cmp(&b.1))
        .unwrap();
    let request = ChromatogramRequest::new(vec![
        ChromatogramTrace::xic(mz, Some(&filter)),
        ChromatogramTrace::xic(1.0e5, Some(&filter)),
    ])
    .with_tolerance(MassTolerance::Ppm(10.0))
    .with_scan_range(first.index() as i32 + 1, reader.len() as i32);
    let chromatograms = reader.chromatograms(&request)?;
    let target = chromatograms.get(0).unwrap();
    let absent = chromatograms.get(1).unwrap();
    assert_eq!(target.scans()[0], first.index() as i32 + 1);
    assert!(target.intensity()[0] > 0.0);
    assert_eq!(target.scans(), absent.scans());
    assert!(absent.intensity().iter().all(|&i| i == 0.0));
    Ok(())
}

#[test]
fn bad_requests_return_errors_and_leave_the_reader_usable() -> io::Result<()> {
    let reader = RawFileReader::open(FIXTURE)?;
    let last = reader.len() as i32;
    let bad = [
        ChromatogramRequest::new(vec![ChromatogramTrace::tic(Some("not a filter {{"))]),
        ChromatogramRequest::new(vec![ChromatogramTrace::tic(None)]).with_scan_range(1, last + 10),
        ChromatogramRequest::new(vec![ChromatogramTrace::tic(None)]).with_scan_range(5, 2),
        ChromatogramRequest::new(vec![ChromatogramTrace::tic(None)]).with_scan_range(-3, 2),
        ChromatogramRequest::new(vec![ChromatogramTrace {
            trace_type: TraceType::MassRange,
            filter: None,
            mass_ranges: Vec::new(),
        }]),
        ChromatogramRequest::new(vec![ChromatogramTrace::mass_range(500.0, 400.0, None)]),
        ChromatogramRequest::new(vec![ChromatogramTrace {
            trace_type: TraceType::Analog1,
            filter: None,
            mass_ranges: Vec::new(),
        }]),
        ChromatogramRequest::new(vec![ChromatogramTrace::xic(400.0, None)])
            .with_tolerance(MassTolerance::Ppm(-5.0)),
    ];
    for request in &bad {
        let error = reader.chromatograms(request).err().unwrap();
        assert_eq!(error.kind(), io::ErrorKind::InvalidInput, "{request:?}");
        assert!(!error.to_string().is_empty());
    }
    assert!(reader.get(0).is_some());
    assert!(reader.chromatograms(&ChromatogramRequest::new(Vec::new()))?.is_empty());
    Ok(())
}
