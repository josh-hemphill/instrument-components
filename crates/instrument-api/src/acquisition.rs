//! Owned, bounded collections and calibrated acquisition results. No wire notation.
use super::{invalid, Result};

/// A nonempty set of explicitly authorized channels. Order is retained; duplicates fail.
#[derive(Debug, Clone, PartialEq, Eq)]
pub struct ChannelSelection(Vec<u32>);
impl ChannelSelection {
    pub const MAX_CHANNELS: usize = 1024;
    pub fn new(channels: impl IntoIterator<Item = u32>) -> Result<Self> {
        let channels: Vec<_> = channels.into_iter().take(Self::MAX_CHANNELS + 1).collect();
        if channels.is_empty()
            || channels.len() > Self::MAX_CHANNELS
            || channels.contains(&0)
            || channels
                .iter()
                .copied()
                .collect::<std::collections::BTreeSet<_>>()
                .len()
                != channels.len()
        {
            return Err(invalid("1..1024 unique positive channels required"));
        }
        Ok(Self(channels))
    }
    /// Inclusive ascending range, expanded before the driver maps physical addresses.
    pub fn range(first: u32, last: u32) -> Result<Self> {
        if first == 0
            || last < first
            || u64::from(last) - u64::from(first) >= Self::MAX_CHANNELS as u64
        {
            return Err(invalid("invalid or oversized channel range"));
        }
        Self::new(first..=last)
    }
    pub fn channels(&self) -> &[u32] {
        &self.0
    }
}

#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub enum WaveformRepresentation {
    Samples,
    MinMaxEnvelope,
}
/// An envelope retains one start time and duration for each min/max pair, rather
/// than inventing a chronological ordering between the extrema within that bin.
#[derive(Debug, Clone, PartialEq)]
pub struct CalibratedWaveform {
    pub time_s: Vec<f64>,
    pub volts: Vec<f64>,
    pub representation: WaveformRepresentation,
    pub envelope_bin_duration_s: Option<f64>,
}
impl CalibratedWaveform {
    pub fn is_valid(&self) -> bool {
        let n = self.volts.len();
        if self.time_s.is_empty()
            || self.time_s.len() > 1_000_000
            || (self.representation == WaveformRepresentation::Samples && self.time_s.len() != n)
            || (self.representation == WaveformRepresentation::MinMaxEnvelope
                && (n % 2 != 0 || self.time_s.len() != n / 2))
        {
            return false;
        }
        if n == 0
            || n > 1_000_000
            || !self.volts.iter().all(|v| v.is_finite())
            || !self.time_s.iter().all(|v| v.is_finite())
        {
            return false;
        }
        match self.representation {
            WaveformRepresentation::Samples => {
                self.time_s.len() == n
                    && self.envelope_bin_duration_s.is_none()
                    && self.time_s.windows(2).all(|p| p[1] > p[0])
            }
            WaveformRepresentation::MinMaxEnvelope => {
                n % 2 == 0
                    && self.time_s.len() == n / 2
                    && self
                        .envelope_bin_duration_s
                        .map(|v| v.is_finite() && v > 0.0)
                        .unwrap_or(false)
                    && self.time_s.windows(2).all(|p| p[1] > p[0])
                    && self.volts.chunks_exact(2).all(|p| p[0] <= p[1])
            }
        }
    }
}
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub enum SpectrumRepresentation {
    PointSamples,
    PeakBins,
}
#[derive(Debug, Clone, PartialEq)]
pub struct SpectrumTrace {
    pub frequency_hz: Vec<f64>,
    pub amplitude_dbm: Vec<f64>,
    pub start_hz: f64,
    pub stop_hz: f64,
    pub resolution_bandwidth_hz: f64,
    /// None when the device exposes a filter state but no calibrated numeric bandwidth.
    pub video_bandwidth_hz: Option<f64>,
    pub video_filter_enabled: Option<bool>,
    pub reference_level_dbm: f64,
    pub db_per_division: f64,
    pub representation: SpectrumRepresentation,
    pub bin_width_hz: Option<f64>,
    pub input_impedance_ohms: Option<f64>,
    pub dbm_calibration_impedance_ohms: Option<f64>,
}
impl SpectrumTrace {
    pub fn is_valid(&self) -> bool {
        self.bin_width_hz
            .map(|v| v.is_finite() && v > 0.0)
            .unwrap_or(self.representation == SpectrumRepresentation::PointSamples)
            && self
                .input_impedance_ohms
                .map(|v| v.is_finite() && v > 0.0)
                .unwrap_or(true)
            && self
                .dbm_calibration_impedance_ohms
                .map(|v| v.is_finite() && v > 0.0)
                .unwrap_or(true)
            && self.amplitude_dbm.len() >= 2
            && self.amplitude_dbm.len() <= 1_000_000
            && self.frequency_hz.len() == self.amplitude_dbm.len()
            && self.frequency_hz.iter().all(|v| v.is_finite() && *v >= 0.0)
            && self.amplitude_dbm.iter().all(|v| v.is_finite())
            && self.frequency_hz.windows(2).all(|p| p[1] > p[0])
            && self.start_hz.is_finite()
            && self.start_hz >= 0.0
            && self.stop_hz.is_finite()
            && self.stop_hz > self.start_hz
            && self.frequency_hz.first() == Some(&self.start_hz)
            && self.frequency_hz.last() == Some(&self.stop_hz)
            && self.resolution_bandwidth_hz.is_finite()
            && self.resolution_bandwidth_hz > 0.0
            && self
                .video_bandwidth_hz
                .map(|v| v.is_finite() && v > 0.0)
                .unwrap_or(true)
            && self.reference_level_dbm.is_finite()
            && self.db_per_division.is_finite()
            && self.db_per_division > 0.0
    }
}

/// Unit-explicit logarithmic spectrum; no implicit impedance conversion.
#[derive(Debug, Clone, PartialEq)]
pub struct SpectrumCapture {
    pub frequency_hz: Vec<f64>,
    pub amplitudes: Vec<f64>,
    pub amplitude_unit: super::SpectrumAmplitudeUnit,
    /// Display-reported duration; may be quantized by the device.
    pub reported_sweep_time_seconds: Option<f64>,
    pub start_hz: f64,
    pub stop_hz: f64,
    pub resolution_bandwidth_hz: f64,
    /// None when the device exposes a filter state but no calibrated numeric bandwidth.
    pub video_bandwidth_hz: Option<f64>,
    pub video_filter_enabled: Option<bool>,
    pub reference_level: f64,
    pub db_per_division: f64,
    pub representation: SpectrumRepresentation,
    pub bin_width_hz: Option<f64>,
    pub input_impedance_ohms: Option<f64>,
    pub dbm_calibration_impedance_ohms: Option<f64>,
}
impl SpectrumCapture {
    pub fn is_valid(&self) -> bool {
        (self.amplitude_unit != super::SpectrumAmplitudeUnit::Dbv
            || self.dbm_calibration_impedance_ohms.is_none())
            && self
                .reported_sweep_time_seconds
                .map(|v| v.is_finite() && v > 0.0)
                .unwrap_or(true)
            && self
                .bin_width_hz
                .map(|v| v.is_finite() && v > 0.0)
                .unwrap_or(self.representation == SpectrumRepresentation::PointSamples)
            && self
                .input_impedance_ohms
                .map(|v| v.is_finite() && v > 0.0)
                .unwrap_or(true)
            && self
                .dbm_calibration_impedance_ohms
                .map(|v| v.is_finite() && v > 0.0)
                .unwrap_or(true)
            && self.amplitudes.len() >= 2
            && self.amplitudes.len() <= 1_000_000
            && self.frequency_hz.len() == self.amplitudes.len()
            && self.frequency_hz.iter().all(|v| v.is_finite() && *v >= 0.0)
            && self.amplitudes.iter().all(|v| v.is_finite())
            && self.frequency_hz.windows(2).all(|p| p[1] > p[0])
            && self.start_hz.is_finite()
            && self.start_hz >= 0.0
            && self.stop_hz.is_finite()
            && self.stop_hz > self.start_hz
            && self.frequency_hz.first() == Some(&self.start_hz)
            && self.frequency_hz.last() == Some(&self.stop_hz)
            && self.resolution_bandwidth_hz.is_finite()
            && self.resolution_bandwidth_hz > 0.0
            && self
                .video_bandwidth_hz
                .map(|v| v.is_finite() && v > 0.0)
                .unwrap_or(true)
            && self.reference_level.is_finite()
            && self.db_per_division.is_finite()
            && self.db_per_division > 0.0
    }
}

#[derive(Debug, Clone, PartialEq)]
pub struct AmplitudeReading {
    pub value: f64,
    pub unit: super::AmplitudeUnit,
}

#[cfg(test)]
mod spectrum_capture_tests {
    use super::*;
    use crate::catalog::{CatalogReply, CatalogRequest, SpectrumAmplitudeUnit};
    fn sample() -> SpectrumCapture {
        SpectrumCapture {
            frequency_hz: vec![100.0, 200.0],
            amplitudes: vec![-42.0, -37.0],
            start_hz: 100.0,
            stop_hz: 200.0,
            resolution_bandwidth_hz: 10.0,
            video_bandwidth_hz: None,
            video_filter_enabled: None,
            reference_level: -10.0,
            db_per_division: 5.0,
            representation: SpectrumRepresentation::PointSamples,
            bin_width_hz: None,
            input_impedance_ohms: Some(50.0),
            dbm_calibration_impedance_ohms: None,
            amplitude_unit: SpectrumAmplitudeUnit::Dbv,
            reported_sweep_time_seconds: Some(1014.0),
        }
    }
    #[test]
    fn unit_aware_reply_preserves_dimension_and_rejects_false_power_provenance() {
        let value = sample();
        assert!(value.is_valid());
        CatalogReply::SpectrumCapture(value.clone())
            .validate(&CatalogRequest::SpectrumAnalyzerFetchSpectrum)
            .unwrap();
        assert!(CatalogReply::SpectrumCapture(value.clone())
            .validate(&CatalogRequest::SpectrumAnalyzerFetchTrace)
            .is_err());
        let mut bad = value.clone();
        bad.dbm_calibration_impedance_ohms = Some(50.0);
        assert!(!bad.is_valid());
        bad.amplitude_unit = SpectrumAmplitudeUnit::Dbm;
        assert!(bad.is_valid());
        for time in [0.0, f64::NAN, f64::INFINITY] {
            let mut bad = value.clone();
            bad.reported_sweep_time_seconds = Some(time);
            assert!(!bad.is_valid());
        }
        let mut bad = value;
        bad.amplitudes[0] = f64::NAN;
        assert!(!bad.is_valid());
    }
}

#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub enum SpectrumTimeBasis {
    NominalSweepPositions,
}
/// Unit-explicit logarithmic spectrum; no implicit impedance conversion.
#[derive(Debug, Clone, PartialEq)]
pub struct SpectrumTimeTrace {
    pub nominal_time_s: Vec<f64>,
    pub amplitudes: Vec<f64>,
    pub amplitude_unit: super::SpectrumAmplitudeUnit,
    /// Display-reported duration; may be quantized by the device.
    pub reported_sweep_time_seconds: f64,
    pub carrier_hz: f64,
    pub time_basis: SpectrumTimeBasis,
    pub resolution_bandwidth_hz: f64,
    /// None when the device exposes a filter state but no calibrated numeric bandwidth.
    pub video_bandwidth_hz: Option<f64>,
    pub video_filter_enabled: Option<bool>,
    pub reference_level: f64,
    pub db_per_division: f64,
    pub representation: SpectrumRepresentation,
    pub bin_duration_s: f64,
    pub input_impedance_ohms: Option<f64>,
    pub dbm_calibration_impedance_ohms: Option<f64>,
}
impl SpectrumTimeTrace {
    pub fn is_valid(&self) -> bool {
        (self.amplitude_unit != super::SpectrumAmplitudeUnit::Dbv
            || self.dbm_calibration_impedance_ohms.is_none())
            && self.reported_sweep_time_seconds.is_finite()
            && self.reported_sweep_time_seconds > 0.0
            && self.bin_duration_s.is_finite()
            && self.bin_duration_s > 0.0
            && self.representation == SpectrumRepresentation::PeakBins
            && self
                .input_impedance_ohms
                .map(|v| v.is_finite() && v > 0.0)
                .unwrap_or(true)
            && self
                .dbm_calibration_impedance_ohms
                .map(|v| v.is_finite() && v > 0.0)
                .unwrap_or(true)
            && self.amplitudes.len() >= 2
            && self.amplitudes.len() <= 1_000_000
            && self.nominal_time_s.len() == self.amplitudes.len()
            && self
                .nominal_time_s
                .iter()
                .all(|v| v.is_finite() && *v >= 0.0)
            && self.amplitudes.iter().all(|v| v.is_finite())
            && self.nominal_time_s.windows(2).all(|p| p[1] > p[0])
            && self.carrier_hz.is_finite()
            && self.carrier_hz >= 0.0
            && self.nominal_time_s.first() == Some(&0.0)
            && self.nominal_time_s.last() == Some(&self.reported_sweep_time_seconds)
            && self.bin_duration_s
                == self.reported_sweep_time_seconds / (self.nominal_time_s.len() - 1) as f64
            && self
                .nominal_time_s
                .iter()
                .enumerate()
                .take(self.nominal_time_s.len() - 1)
                .all(|(i, t)| *t == i as f64 * self.bin_duration_s)
            && self.resolution_bandwidth_hz.is_finite()
            && self.resolution_bandwidth_hz > 0.0
            && self
                .video_bandwidth_hz
                .map(|v| v.is_finite() && v > 0.0)
                .unwrap_or(true)
            && self.reference_level.is_finite()
            && self.db_per_division.is_finite()
            && self.db_per_division > 0.0
    }
}
