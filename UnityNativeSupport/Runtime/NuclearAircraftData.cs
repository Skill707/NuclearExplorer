using System;
using System.Collections.Generic;
using UnityEngine;

namespace NuclearExplorer.UnityData
{
    [Serializable]
    public sealed class DataAttribute
    {
        public string name;
        public string value;
    }

    [Serializable]
    public sealed class DataNode
    {
        public int depth;
        public string element;
        [TextArea] public string value;
        public List<DataAttribute> attributes = new List<DataAttribute>();
    }

    /// <summary>Editable data-only representation; the game resolves its own types and resources.</summary>
    public sealed class NuclearAircraftData : ScriptableObject
    {
        public int formatVersion = 1;
        public string aircraftId;
        public string sourceKey;
        public string recordType;
        public List<DataNode> records = new List<DataNode>();
    }
}
