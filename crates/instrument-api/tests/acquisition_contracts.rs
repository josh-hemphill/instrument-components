use instrument_api::catalog::*;
#[test]
fn selections_are_owned_bounded_and_do_not_expand_to_unlisted_routes() {
    let mut input = vec![8911, 8001, 8003];
    let s = ChannelSelection::new(input.clone()).unwrap();
    input[0] = 1;
    assert_eq!(s.channels(), &[8911, 8001, 8003]);
    assert!(ChannelSelection::new([1, 1]).is_err());
    assert!(ChannelSelection::new([0]).is_err());
    assert!(ChannelSelection::new(std::iter::repeat(1)).is_err());
    assert!(ChannelSelection::range(1, u32::MAX).is_err());
    assert_eq!(
        ChannelSelection::range(u32::MAX - 1, u32::MAX)
            .unwrap()
            .channels(),
        &[u32::MAX - 1, u32::MAX]
    );
}
#[test]
fn envelope_preserves_interval_extrema_instead_of_fake_chronology() {
    let mut w = CalibratedWaveform {
        time_s: vec![-1e-3, 0.0],
        volts: vec![-2., 3., -1., 4.],
        representation: WaveformRepresentation::MinMaxEnvelope,
        envelope_bin_duration_s: Some(1e-3),
    };
    assert!(w.is_valid());
    w.volts.swap(0, 1);
    assert!(!w.is_valid());
    w.volts.swap(0, 1);
    w.representation = WaveformRepresentation::Samples;
    assert!(!w.is_valid());
    w.representation = WaveformRepresentation::MinMaxEnvelope;
    w.time_s[0] = f64::NAN;
    assert!(!w.is_valid());
}
#[test]
fn trace_rejects_ambiguous_axis_or_invalid_metadata() {
    let mut s = SpectrumTrace {
        frequency_hz: vec![0., 1., 2.],
        amplitude_dbm: vec![-20., -10., -20.],
        start_hz: 0.,
        stop_hz: 2.,
        resolution_bandwidth_hz: 3.,
        video_bandwidth_hz: Some(1.),
        video_filter_enabled: None,
        reference_level_dbm: 0.,
        db_per_division: 10.,
        representation: SpectrumRepresentation::PointSamples,
        bin_width_hz: None,
        input_impedance_ohms: None,
        dbm_calibration_impedance_ohms: None,
    };
    assert!(s.is_valid());
    s.frequency_hz[1] = 0.;
    assert!(!s.is_valid());
    s.frequency_hz[1] = 1.;
    s.video_bandwidth_hz = Some(0.);
    assert!(!s.is_valid());
}

#[test]
fn marker_amplitude_accepts_logarithmic_units_without_weakening_fixed_dbm() {
    let reply = |unit| {
        CatalogReply::Quantity(Quantity {
            value: -42.75,
            unit,
            status: instrument_api::MeasurementStatus::Valid,
        })
    };
    let marker = CatalogRequest::SpectrumAnalyzerMarkerY;
    for unit in [Unit::Dbm, Unit::Dbv] {
        assert!(reply(unit).validate(&marker).is_ok());
    }
    for unit in [
        Unit::Volt,
        Unit::Watt,
        Unit::Unknown,
        Unit::SpectrumLogAmplitude,
    ] {
        assert!(reply(unit).validate(&marker).is_err());
    }
    assert!(reply(Unit::Dbv)
        .validate(&CatalogRequest::RfReceiverMeasurePower)
        .is_err());
}
