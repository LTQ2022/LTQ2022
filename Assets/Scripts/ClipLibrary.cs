using System;
using System.Collections.Generic;
using UnityEngine;

// Filled by BuildAll.Setup: per-vehicle "showcase" AnimationClips (FBX
// sub-assets) for inspect mode, played at runtime through Playables.
public class ClipLibrary : ScriptableObject
{
    [Serializable]
    public class Entry
    {
        public string key;
        public string clipName;
        public AnimationClip clip;
    }

    public List<Entry> entries = new List<Entry>();

    public AnimationClip Find(string key)
    {
        foreach (var e in entries) if (e.key == key && e.clip != null) return e.clip;
        return null;
    }
}
