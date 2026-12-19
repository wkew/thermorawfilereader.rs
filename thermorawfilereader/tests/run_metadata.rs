use std::io;

use thermorawfilereader::RawFileReader;

const FIXTURE: &str = "../tests/data/small.RAW";

#[test]
fn tune_data_records() -> io::Result<()> {
    let reader = RawFileReader::open(FIXTURE)?;
    let count = reader.tune_data_count();
    assert!(count > 0);
    for index in 0..count {
        let tune = reader.tune_data(index).unwrap();
        assert!(!tune.is_empty());
        assert!(tune.iter().any(|entry| !entry.label.is_empty()));
    }
    assert!(reader.tune_data(count).is_none());
    assert!(reader.tune_data(usize::MAX).is_none());
    Ok(())
}

#[test]
fn error_log_entries() -> io::Result<()> {
    let reader = RawFileReader::open(FIXTURE)?;
    let log = reader.error_log()?;
    for entry in &log {
        assert!(entry.time >= 0.0);
        assert!(!entry.message.is_empty());
    }
    Ok(())
}

#[test]
fn sample_information_includes_the_file_description_fields() -> io::Result<()> {
    let reader = RawFileReader::open(FIXTURE)?;
    let info = reader.sample_information()?;
    let description = reader.file_description();
    let value = |label: &str| info.get_label(label).unwrap().value.to_string();
    assert_eq!(Some(value("SampleId").as_str()), description.sample_id());
    assert_eq!(Some(value("SampleName").as_str()), description.sample_name());
    assert_eq!(Some(value("Vial").as_str()), description.sample_vial());
    assert_eq!(Some(value("Comment").as_str()), description.sample_comment());
    for label in [
        "SampleType",
        "Barcode",
        "BarcodeStatus",
        "CalibrationLevel",
        "CalibrationFile",
        "InstrumentMethodFile",
        "ProcessingMethodFile",
        "RawFileName",
        "Path",
        "RowNumber",
        "SampleVolume",
        "SampleWeight",
        "DilutionFactor",
        "IstdAmount",
    ] {
        assert!(info.get_label(label).is_some(), "{label}");
    }
    value("InjectionVolume").parse::<f64>().unwrap();
    value("RowNumber").parse::<i32>().unwrap();
    Ok(())
}
