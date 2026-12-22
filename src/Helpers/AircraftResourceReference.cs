using System.Text;

namespace UnityExplorer.Helpers
{
    // Describes a loaded Unity resource without storing the process-specific instance ID.
    internal static class AircraftResourceReference
    {
        internal static string Describe(UnityEngine.Object resource)
        {
            if (!resource)
                throw new ArgumentNullException(nameof(resource));

            Component component = resource as Component;
            GameObject gameObject = resource as GameObject;
            Transform transform = component ? component.transform : gameObject ? gameObject.transform : null;
            if (!transform)
                return resource.name ?? string.Empty;

            var path = new List<string>();
            for (Transform current = transform; current; current = current.parent)
                path.Add(current.name ?? string.Empty);
            path.Reverse();
            var result = new StringBuilder();
            foreach (string part in path)
                result.Append(part.Length).Append(':').Append(part);
            return result.ToString();
        }

        internal static UnityEngine.Object Resolve(Type type, string description)
        {
            UnityEngine.Object match = null;
            foreach (UnityEngine.Object candidate in RuntimeHelper.FindObjectsOfTypeAll(type))
            {
                if (!candidate || candidate.GetType() != type || Describe(candidate) != description)
                    continue;
                if (match && match != candidate)
                    throw new InvalidOperationException("Resource reference is ambiguous: " + type.FullName + " / " + description);
                match = candidate;
            }
            if (!match)
                throw new InvalidOperationException("Resource is not loaded: " + type.FullName + " / " + description);
            return match;
        }
    }
}
