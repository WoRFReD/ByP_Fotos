using System.Speech.Synthesis;

namespace AsistenteFotosAndroid.Services;

public class VoiceGuideService : IDisposable
{
    private SpeechSynthesizer? _synth;
    public bool IsEnabled { get; set; }

    public VoiceGuideService()
    {
        try
        {
            _synth = new SpeechSynthesizer();
            _synth.SetOutputToDefaultAudioDevice();
            _synth.Rate = -1; // Slightly slower, clearer for older adults

            var spanishVoice = _synth.GetInstalledVoices()
                .FirstOrDefault(v => v.Enabled && v.VoiceInfo.Culture.Name.StartsWith("es", StringComparison.OrdinalIgnoreCase));

            if (spanishVoice != null)
            {
                _synth.SelectVoice(spanishVoice.VoiceInfo.Name);
            }
        }
        catch
        {
            _synth = null;
        }
    }

    public void Speak(string text)
    {
        if (!IsEnabled || _synth == null || string.IsNullOrWhiteSpace(text))
            return;

        try
        {
            _synth.SpeakAsyncCancelAll();
            _synth.SpeakAsync(text);
        }
        catch { }
    }

    public void Stop()
    {
        try { _synth?.SpeakAsyncCancelAll(); } catch { }
    }

    public void Dispose()
    {
        try
        {
            _synth?.SpeakAsyncCancelAll();
            _synth?.Dispose();
        }
        catch { }
    }
}
