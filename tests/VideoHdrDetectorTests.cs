using System;
using System.Collections.Generic;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using XFiles.Services;

namespace XFiles.Tests
{
    [TestClass]
    public class VideoHdrDetectorTests
    {
        [TestMethod]
        public void Classify_TransferFunction2084_ReturnsHdr10()
        {
            var props = new Dictionary<Guid, object>
            {
                [VideoHdrDetector.MfMtTransferFunction] = VideoHdrDetector.MfVideoTransFunc2084,
                [VideoHdrDetector.MfMtVideoPrimaries] = VideoHdrDetector.MfVideoPrimariesBt2020,
            };

            var range = VideoHdrDetector.Classify(props, "HEVC", 2, "Ice.Age.2002.mkv", out string reason);

            Assert.AreEqual(VideoDynamicRange.Hdr10, range);
            StringAssert.Contains(reason, "2084");
        }

        [TestMethod]
        public void Classify_TransferFunctionHlg_ReturnsHlg()
        {
            var props = new Dictionary<Guid, object>
            {
                [VideoHdrDetector.MfMtTransferFunction] = VideoHdrDetector.MfVideoTransFuncHlg,
            };

            var range = VideoHdrDetector.Classify(props, "HEVC", 2, "Nature.mkv", out _);

            Assert.AreEqual(VideoDynamicRange.Hlg, range);
        }

        [TestMethod]
        public void Classify_Bt2020PrimariesWithoutTransferFunctionDoesNotImplyHdr10()
        {
            var props = new Dictionary<Guid, object>
            {
                [VideoHdrDetector.MfMtVideoPrimaries] = VideoHdrDetector.MfVideoPrimariesBt2020,
            };

            var range = VideoHdrDetector.Classify(props, "HEVC", 2, "Movie.mkv", out _);

            Assert.AreEqual(VideoDynamicRange.Sdr, range);
        }

        [TestMethod]
        public void Classify_ExplicitBt709Metadata_NeverOverriddenByFilename()
        {
            var props = new Dictionary<Guid, object>
            {
                [VideoHdrDetector.MfMtTransferFunction] = 5u, // MFVideoTransFunc_709
                [VideoHdrDetector.MfMtVideoPrimaries] = 2u,   // MFVideoPrimaries_BT709
            };

            var range = VideoHdrDetector.Classify(props, "HEVC", 2, "Ice.Age.2160p.HDR10.mkv", out _);

            Assert.AreEqual(VideoDynamicRange.Sdr, range);
        }

        [TestMethod]
        public void Classify_MissingMetadataWithHevcAndHdr10Filename_ReturnsHdr10()
        {
            var props = new Dictionary<Guid, object>();

            var range = VideoHdrDetector.Classify(
                props,
                "HEVC",
                VideoHdrDetector.HevcMain10ProfileId,
                "A.Era.do.Gelo.2002.2160p.UHD.HDR10.DUAL.mkv",
                out _);

            Assert.AreEqual(VideoDynamicRange.Hdr10, range);
        }

        [TestMethod]
        public void Classify_MissingMetadataWithH264AndPlainFilename_ReturnsSdr()
        {
            var props = new Dictionary<Guid, object>();

            var range = VideoHdrDetector.Classify(props, "H264", 100, "Andor.S01E04.1080p.WEB-DL.mkv", out _);

            Assert.AreEqual(VideoDynamicRange.Sdr, range);
        }

        [TestMethod]
        public void SelectBestHdr10ModeIndex_PrefersMatchingResolutionBt2020RefreshAndBitDepth()
        {
            var current = new DisplayModeCandidate(0, 3840, 2160, 60.0, 24, isBt2020: false, isSmpte2084Supported: false);
            var modes = new[]
            {
                new DisplayModeCandidate(0, 3840, 2160, 60.0, 24, isBt2020: false, isSmpte2084Supported: false),
                new DisplayModeCandidate(1, 1920, 1080, 60.0, 30, isBt2020: true,  isSmpte2084Supported: true),
                new DisplayModeCandidate(2, 3840, 2160, 60.0, 24, isBt2020: true,  isSmpte2084Supported: true),
                new DisplayModeCandidate(3, 3840, 2160, 60.0, 30, isBt2020: true,  isSmpte2084Supported: true),
                new DisplayModeCandidate(4, 3840, 2160, 23.976, 30, isBt2020: true, isSmpte2084Supported: true),
                new DisplayModeCandidate(5, 3840, 2160, 60.0, 36, isBt2020: true,  isSmpte2084Supported: true, stereoEnabled: true),
            };

            int best = VideoHdrDetector.SelectBestHdr10ModeIndex(modes, current);

            Assert.AreEqual(3, best);
        }

        [TestMethod]
        public void SelectBestHdr10ModeIndex_NoHdrModes_ReturnsMinusOne()
        {
            var current = new DisplayModeCandidate(0, 1920, 1080, 60.0, 24, isBt2020: false, isSmpte2084Supported: false);
            var modes = new[]
            {
                new DisplayModeCandidate(0, 1920, 1080, 60.0, 24, isBt2020: false, isSmpte2084Supported: false),
                new DisplayModeCandidate(1, 3840, 2160, 60.0, 24, isBt2020: false, isSmpte2084Supported: false),
            };

            int best = VideoHdrDetector.SelectBestHdr10ModeIndex(modes, current);

            Assert.AreEqual(-1, best);
        }
    }
}
