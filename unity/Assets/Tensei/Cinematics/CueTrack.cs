using System;
using UnityEngine;
using UnityEngine.Playables;
using UnityEngine.Timeline;

namespace Tensei.Cinematics
{
    /// <summary>Receives timeline cues (the sequence logic lives in code, the timing in the TimelineAsset).</summary>
    public interface ICueSink
    {
        void OnCue(string cue, int index, float t01, bool first);
    }

    [Serializable]
    public class CueBehaviour : PlayableBehaviour
    {
        public string Cue; public int Index; public ICueSink Sink;
        bool _started;
        public override void PrepareFrame(Playable playable, FrameData info)
        {
            double d = playable.GetDuration();
            float t = d > 0 ? Mathf.Clamp01((float)(playable.GetTime() / d)) : 1f;
            Sink?.OnCue(Cue, Index, t, !_started);
            _started = true;
        }
        public override void OnBehaviourPause(Playable playable, FrameData info)
        {
            if (_started) Sink?.OnCue(Cue, Index, 1f, false);
        }
    }

    [Serializable]
    public class CueClip : PlayableAsset, ITimelineClipAsset
    {
        public string Cue; public int Index;
        public ClipCaps clipCaps => ClipCaps.None;
        public override Playable CreatePlayable(PlayableGraph graph, GameObject owner)
        {
            var p = ScriptPlayable<CueBehaviour>.Create(graph);
            var b = p.GetBehaviour();
            b.Cue = Cue; b.Index = Index; b.Sink = owner != null ? owner.GetComponent<ICueSink>() : null;
            return p;
        }
    }

    /// <summary>Generic cue track (ending parts, opening parts).</summary>
    [TrackClipType(typeof(CueClip))]
    public class CueTrack : TrackAsset { }

    /// <summary>The opening's per-student name call (50-unity-client §6): one clip per student, generated at runtime
    /// from the roster (order: marker id). Each clip cuts to the student, plays the king's call and raises the head.</summary>
    [TrackClipType(typeof(CueClip))]
    public class NameCallTrack : TrackAsset { }
}
