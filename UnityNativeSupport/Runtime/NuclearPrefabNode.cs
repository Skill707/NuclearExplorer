using System.Collections.Generic;
using UnityEngine;

namespace NuclearExplorer.UnityData
{
    /// <summary>Stores the data of game components without requiring their assemblies in the Editor.</summary>
    public sealed class NuclearPrefabNode : MonoBehaviour
    {
        public int formatVersion = 1;
        public string prefabField;
        public string nodeId;
        public string origin;
        public bool present = true;
        public List<DataNode> records = new List<DataNode>();
    }
}
