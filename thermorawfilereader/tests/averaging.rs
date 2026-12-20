use std::io;

use thermorawfilereader::{AverageRequest, MassTolerance, RawFileReader};

const FIXTURE: &str = "../tests/data/small.RAW";

fn ms1_scans(reader: &RawFileReader) -> (String, Vec<i32>) {
    let filter = reader
        .iter()
        .find(|s| s.ms_level() == 1)
        .unwrap()
        .filter_string()
        .unwrap()
        .to_string();
    let scans = reader
        .iter()
        .filter(|s| s.filter_string() == Some(filter.as_str()))
        .map(|s| s.index() as i32 + 1)
        .collect();
    (filter, scans)
}

#[test]
fn averaging_one_scan_returns_that_scan() -> io::Result<()> {
    let reader = RawFileReader::open(FIXTURE)?;
    let (_, scans) = ms1_scans(&reader);
    let averaged = reader.average_spectra(&AverageRequest::scans(vec![scans[0]]))?;
    let scan = reader.get(scans[0] as usize - 1).unwrap();
    assert_eq!(averaged.scans_combined, 1);
    assert_eq!(averaged.spectrum.index(), scan.index());
    assert_eq!(averaged.spectrum.ms_level(), 1);
    assert_eq!(averaged.spectrum.mode(), scan.mode());
    assert_eq!(averaged.spectrum.filter_string(), scan.filter_string());
    let (a, b) = (averaged.spectrum.data().unwrap(), scan.data().unwrap());
    assert_eq!(a.mz(), b.mz());
    assert_eq!(a.intensity(), b.intensity());

    let centroids = averaged.centroids.unwrap();
    let stored = reader
        .get_spectrum_data(scans[0] as usize - 1, true)
        .unwrap();
    assert_eq!(centroids.data().unwrap().mz(), stored.mz());
    assert_eq!(centroids.data().unwrap().intensity(), stored.intensity());
    let extended = averaged.extended.unwrap();
    assert_eq!(extended.noise().unwrap().len(), stored.len());
    assert_eq!(extended.resolution().unwrap().len(), stored.len());
    Ok(())
}

#[test]
fn ranges_combine_the_scans_matching_the_filter() -> io::Result<()> {
    let reader = RawFileReader::open(FIXTURE)?;
    let (filter, scans) = ms1_scans(&reader);
    let request = AverageRequest::scan_range(1, reader.len() as i32)
        .with_filter(&filter)
        .with_tolerance(MassTolerance::Ppm(5.0));
    let by_range = reader.average_spectra(&request)?;
    assert_eq!(by_range.scans_combined, scans.len());
    assert_eq!(by_range.spectrum.filter_string(), Some(filter.as_str()));

    let by_list = reader.average_spectra(
        &AverageRequest::scans(scans.clone()).with_tolerance(MassTolerance::Ppm(5.0)),
    )?;
    assert_eq!(by_list.scans_combined, scans.len());
    assert_eq!(
        by_list.spectrum.data().unwrap().mz(),
        by_range.spectrum.data().unwrap().mz()
    );

    let first = reader.get(0).unwrap().time();
    let last = reader.get(reader.len() - 1).unwrap().time();
    let by_time = reader.average_spectra(
        &AverageRequest::time_range(first, last)
            .with_filter(&filter)
            .with_tolerance(MassTolerance::Ppm(5.0)),
    )?;
    assert_eq!(by_time.scans_combined, scans.len());
    assert_eq!(
        by_time.spectrum.data().unwrap().intensity(),
        by_range.spectrum.data().unwrap().intensity()
    );

    let centroids = by_range.centroids.unwrap();
    let extended = by_range.extended.unwrap();
    let n = centroids.data().unwrap().len();
    assert!(n > 0);
    assert_eq!(extended.noise().unwrap().len(), n);
    assert_eq!(extended.baseline().unwrap().len(), n);
    assert_eq!(extended.charge().unwrap().len(), n);

    let without_reference = reader.average_spectra(&request.with_reference_peaks(false))?;
    assert_eq!(without_reference.scans_combined, scans.len());
    Ok(())
}

#[test]
fn bad_requests_return_errors_and_leave_the_reader_usable() -> io::Result<()> {
    let reader = RawFileReader::open(FIXTURE)?;
    let (filter, _) = ms1_scans(&reader);
    let last = reader.len() as i32;
    let bad = [
        AverageRequest::scan_range(1, last).with_filter("not a filter {{"),
        AverageRequest::scan_range(1, last + 10),
        AverageRequest::scan_range(9, 2),
        AverageRequest::scan_range(0, 2),
        AverageRequest::scans(Vec::new()),
        AverageRequest::scans(vec![1, last + 1]),
        AverageRequest::scans(vec![1, 2]),
        AverageRequest::scans(vec![1]).with_filter(&filter),
        AverageRequest::time_range(5.0, 1.0),
        AverageRequest::time_range(1.0e4, 2.0e4).with_filter(&filter),
        AverageRequest::scan_range(1, last).with_filter("ITMS + c NSI Full ms10 100.0000@cid35.00"),
        AverageRequest::scan_range(1, last).with_tolerance(MassTolerance::Da(f64::NAN)),
    ];
    for request in &bad {
        let error = reader.average_spectra(request).err().unwrap();
        assert_eq!(error.kind(), io::ErrorKind::InvalidInput, "{request:?}");
        assert!(!error.to_string().is_empty());
    }
    assert!(reader.get(0).is_some());
    Ok(())
}

const EXCEPTION: u8 = 8;
const REFERENCE: u8 = 16;

#[test]
fn single_scan_averages_carry_flags_that_match_excluding_reference_peaks() -> io::Result<()> {
    let reader = RawFileReader::open(FIXTURE)?;
    let (_, scans) = ms1_scans(&reader);
    let request = AverageRequest::scans(vec![scans[0]]);
    let with = reader.average_spectra(&request)?;
    let without = reader.average_spectra(&request.with_reference_peaks(false))?;

    let stored = reader
        .get_extended_spectrum_data(scans[0] as usize - 1, false)
        .unwrap();
    let flags = with.extended.unwrap().flags().unwrap().to_vec();
    assert_eq!(flags, stored.flags().unwrap());
    let keep: Vec<bool> = flags
        .iter()
        .map(|f| f & (EXCEPTION | REFERENCE) == 0)
        .collect();
    assert!(keep.iter().any(|k| !k), "the fixture has flagged peaks");

    let centroids = with.centroids.unwrap();
    let data = centroids.data().unwrap();
    let mz: Vec<f64> = data
        .mz()
        .iter()
        .zip(&keep)
        .filter(|(_, k)| **k)
        .map(|(v, _)| *v)
        .collect();
    let intensity: Vec<f32> = data
        .intensity()
        .iter()
        .zip(&keep)
        .filter(|(_, k)| **k)
        .map(|(v, _)| *v)
        .collect();
    let excluded = without.centroids.unwrap();
    let excluded = excluded.data().unwrap();
    assert_eq!(mz, excluded.mz().to_vec());
    assert_eq!(intensity, excluded.intensity().to_vec());
    let excluded_flags = without.extended.unwrap().flags().unwrap().to_vec();
    assert!(excluded_flags
        .iter()
        .all(|f| f & (EXCEPTION | REFERENCE) == 0));
    Ok(())
}

#[test]
fn multi_scan_averages_have_no_flags() -> io::Result<()> {
    // CommonCore's averager returns every flag as 0, so they are left out rather than
    // reported as unflagged. Excluding reference peaks also changes how peaks merge, so
    // only a second average with reference peaks excluded gives that result.
    let reader = RawFileReader::open(FIXTURE)?;
    let (filter, scans) = ms1_scans(&reader);
    let request = AverageRequest::scan_range(1, reader.len() as i32)
        .with_filter(&filter)
        .with_tolerance(MassTolerance::Ppm(5.0));
    for request in [request.clone(), request.with_reference_peaks(false)] {
        let averaged = reader.average_spectra(&request)?;
        assert_eq!(averaged.scans_combined, scans.len());
        let extended = averaged.extended.unwrap();
        assert!(extended.noise().is_some());
        assert!(extended.flags().is_none());
    }
    Ok(())
}
