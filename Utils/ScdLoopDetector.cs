using System.IO;
using System.Linq;
using VfxEditor.ScdFormat;

namespace Pickles_Playlist_Editor.Utils
{
    internal static class ScdLoopDetector
    {
        public static bool HasBuiltInLoop(string path)
        {
            ScdFile file = ScdFile.Import(path);
            try
            {
                return file.Audio.Any(audio => audio.LoopEnd > audio.LoopStart) ||
                    file.Sounds.Any(sound => sound.Attributes.Value.HasFlag(SoundAttribute.Loop)) ||
                    file.Tracks.Any(track => track.Items.Any(item =>
                        item.Type.Value is TrackCmd.LoopEnd or TrackCmd.EndForLoop or TrackCmd.PlayContinueLoop));
            }
            finally
            {
                file.Dispose();
            }
        }
    }
}
