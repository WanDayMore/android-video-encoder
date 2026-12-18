using System.IO;
using System.Text;
using AndroidVidStream.Desktop.Media;

namespace AndroidVidStream.Desktop.Tests.Media;

public sealed class Mp4VideoRecorderTests
{
    [Fact]
    public void MediaFoundationMp4Recorder_StartedFromStaThreadAndFedFromMtaThread_ProducesPlayableMp4()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), "avs-rec-sta-test-" + Guid.NewGuid().ToString("N"));
        var mp4Path = Path.Combine(tempDir, "sta_capture.mp4");

        try
        {
            Exception? staError = null;
            long recordedFrames = 0;

            // Simulate WPF UI thread (ApartmentState.STA) calling Start/Stop while background MTA thread feeds NV12 & BGRA frames
            var staThread = new Thread(() =>
            {
                try
                {
                    using var recorder = new MediaFoundationMp4Recorder();
                    recorder.Start(mp4Path, width: 320, height: 180, fps: 30, bitrateBps: 1_500_000);
                    Assert.True(recorder.IsRecording);

                    var producer = Task.Run(() =>
                    {
                        var nv12 = new byte[320 * 180 * 3 / 2];
                        nv12.AsSpan(320 * 180).Fill(128);
                        using var bgra = PooledVideoFrame.Rent(320, 180, timestampMs: 0);

                        for (var i = 0; i < 8; i++)
                        {
                            if (i % 2 == 0)
                            {
                                nv12.AsSpan(0, 320 * 180).Fill((byte)(40 + i * 20));
                                recorder.WriteNv12Frame(nv12, 320, 180, 320, 320 * 180);
                            }
                            else
                            {
                                bgra.WritableBgraSpan.Fill((byte)(60 + i * 20));
                                recorder.WriteBgraFrame(bgra);
                            }

                            Thread.Sleep(25);
                        }
                    });

                    producer.Wait(TimeSpan.FromSeconds(5));
                    var saved = recorder.Stop();
                    recordedFrames = recorder.FramesRecorded;

                    Assert.Equal(mp4Path, saved);
                    Assert.False(recorder.IsRecording);
                }
                catch (Exception ex)
                {
                    staError = ex;
                }
            });

            staThread.SetApartmentState(ApartmentState.STA);
            staThread.Start();
            Assert.True(staThread.Join(TimeSpan.FromSeconds(10)), "STA thread deadlocked during MP4 recording!");
            Assert.Null(staError);
            Assert.True(recordedFrames >= 4, $"Expected >= 4 recorded frames, got {recordedFrames}.");

            Assert.True(File.Exists(mp4Path));
            var bytes = File.ReadAllBytes(mp4Path);
            Assert.True(bytes.Length > 1024, $"Expected non-empty finalized MP4, got {bytes.Length} bytes.");

            var ascii = Encoding.ASCII.GetString(bytes);
            Assert.Contains("ftyp", ascii);
            Assert.Contains("moov", ascii);
        }
        finally
        {
            if (Directory.Exists(tempDir))
            {
                Directory.Delete(tempDir, recursive: true);
            }
        }
    }
}
