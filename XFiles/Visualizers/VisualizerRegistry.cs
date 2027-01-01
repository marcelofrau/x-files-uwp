using System;
using System.Collections.Generic;

namespace XFiles.Visualizers
{
    public static class VisualizerRegistry
    {
        private static readonly Type[] VisualizerTypes = new[]
        {
            typeof(Visualizers.RadialSpectrumVisualizer),
            typeof(Visualizers.WaveformVisualizer),
            typeof(Visualizers.PlasmaVisualizer),
            typeof(Visualizers.StarfieldVisualizer),
            typeof(Visualizers.SpiralSpectrumVisualizer),
            typeof(Visualizers.MirrorTunnelVisualizer),
            typeof(Visualizers.FireParticlesVisualizer),
            typeof(Visualizers.LissajousVisualizer),
            typeof(Visualizers.TerrainGeneratorVisualizer),
            typeof(Visualizers.OrbitingCirclesVisualizer),
            typeof(Visualizers.IsometricEqualizerVisualizer),
            typeof(Visualizers.NeonGlareVisualizer),
            typeof(Visualizers.KaleidoscopeVisualizer),
            typeof(Visualizers.ParticleBurstVisualizer),
            typeof(Visualizers.RipplePulseVisualizer),
            typeof(Visualizers.FeedbackTrailVisualizer),
            typeof(Visualizers.VoxelMatrixVisualizer),
            typeof(Visualizers.AnalogVUMeterVisualizer),
            typeof(Visualizers.CircularRadialSpectrumVisualizer),
            typeof(Visualizers.RetroOscilloscopeVisualizer),
            typeof(Visualizers.InfernoCoreVisualizer),
            typeof(Visualizers.WaveformTunnelVisualizer),
            typeof(Visualizers.GeissVisualizer),
            typeof(Visualizers.Xbox360BootVisualizer),
            typeof(Visualizers.InvertedBarsVisualizer),
            typeof(Visualizers.ThreeDOVisualizer),
            typeof(Visualizers.ThreeDWaveVisualizer),
            typeof(Visualizers.ComancheVisualizer),
            typeof(Visualizers.SynthwaveVuMeterVisualizer),
            typeof(Visualizers.ClassicVUMeterVisualizer),
            typeof(Visualizers.NightCityVisualizer),
            typeof(Visualizers.NeonHarborVisualizer),
            typeof(Visualizers.BokehDuskVisualizer),
            typeof(Visualizers.FireflyBokehVisualizer),
            typeof(Visualizers.LightTrailsVisualizer),
            typeof(Visualizers.CrystalCaveVisualizer),
            typeof(Visualizers.VoxelCanyonVisualizer),
            typeof(Visualizers.FloatingVoxelIslandVisualizer),
            typeof(Visualizers.LowPolyMountainsVisualizer),
            typeof(Visualizers.ThreeDOClassicVisualizer),
            typeof(Visualizers.RealTunnelVisualizer)
        };

        public static int Count => VisualizerTypes.Length;

        public static IAudioVisualizer Create(int index)
        {
            if (index < 0 || index >= VisualizerTypes.Length)
                throw new ArgumentOutOfRangeException(nameof(index));
            return (IAudioVisualizer)Activator.CreateInstance(VisualizerTypes[index]);
        }

        public static IAudioVisualizer Resolve(AudioFullscreenMode mode)
        {
            int index;
            switch (mode)
            {
                case AudioFullscreenMode.RadialSpectrum: index = 0; break;
                case AudioFullscreenMode.Waveform: index = 1; break;
                case AudioFullscreenMode.Plasma: index = 2; break;
                case AudioFullscreenMode.Starfield: index = 3; break;
                case AudioFullscreenMode.SpiralSpectrum: index = 4; break;
                case AudioFullscreenMode.MirrorTunnel: index = 5; break;
                case AudioFullscreenMode.FireParticles: index = 6; break;
                case AudioFullscreenMode.Lissajous: index = 7; break;
                case AudioFullscreenMode.TerrainGenerator: index = 8; break;
                case AudioFullscreenMode.OrbitingCircles: index = 9; break;
                case AudioFullscreenMode.IsometricEqualizer: index = 10; break;
                case AudioFullscreenMode.NeonGlare: index = 11; break;
                case AudioFullscreenMode.Kaleidoscope: index = 12; break;
                case AudioFullscreenMode.ParticleBurst: index = 13; break;
                case AudioFullscreenMode.RipplePulse: index = 14; break;
                case AudioFullscreenMode.FeedbackTrail: index = 15; break;
                case AudioFullscreenMode.VoxelMatrix: index = 16; break;
                case AudioFullscreenMode.AnalogVUMeter: index = 17; break;
                case AudioFullscreenMode.CircularRadialSpectrum: index = 18; break;
                case AudioFullscreenMode.RetroOscilloscope: index = 19; break;
                case AudioFullscreenMode.InfernoCore: index = 20; break;
                case AudioFullscreenMode.WaveformTunnel: index = 21; break;
                case AudioFullscreenMode.GeissFluid: index = 22; break;
                case AudioFullscreenMode.Xbox360Boot: index = 23; break;
                case AudioFullscreenMode.InvertedBars: index = 24; break;
                case AudioFullscreenMode.ThreeDO: index = 25; break;
                case AudioFullscreenMode.ThreeDWave: index = 26; break;
                case AudioFullscreenMode.ComancheTerrain: index = 27; break;
                case AudioFullscreenMode.SynthwaveVuMeter: index = 28; break;
                case AudioFullscreenMode.ClassicVUMeter: index = 29; break;
                case AudioFullscreenMode.NightCity: index = 30; break;
                case AudioFullscreenMode.NeonHarbor: index = 31; break;
                case AudioFullscreenMode.BokehDusk: index = 32; break;
                case AudioFullscreenMode.FireflyBokeh: index = 33; break;
                case AudioFullscreenMode.LightTrails: index = 34; break;
                case AudioFullscreenMode.CrystalCave: index = 35; break;
                case AudioFullscreenMode.VoxelCanyon: index = 36; break;
                case AudioFullscreenMode.VoxelArchipelago: index = 37; break;
                case AudioFullscreenMode.LowPolyPeaks: index = 38; break;
                case AudioFullscreenMode.ThreeDOClassic: index = 39; break;
                case AudioFullscreenMode.RealTunnel: index = 40; break;
                default: index = -1; break;
            }
            if (index < 0 || index >= VisualizerTypes.Length)
                return null;
            return (IAudioVisualizer)Activator.CreateInstance(VisualizerTypes[index]);
        }
    }
}
