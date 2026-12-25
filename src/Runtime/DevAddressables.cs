#if BIE5
using System.Collections;
using System.Reflection.Emit;

namespace UnityExplorer.Runtime;

/// <summary>Registers manifest GUID overrides with Unity Addressables without a compile-time package dependency.</summary>
public static class DevAddressables
{
    private const string ProviderId = "NuclearExplorer.DevAddressableProvider";
    private static bool initialized;
    private static Type locationType;
    private static Type resourceLocationInterface;
    private static Type providerBehaviourFlagsType;
    private static int locationConstructorParameterCount;

    internal static void Initialize()
    {
        if (initialized) return;
        Type addressablesType = FindType("UnityEngine.AddressableAssets.Addressables", "Unity.Addressables");
        Type locatorInterface = FindType("UnityEngine.AddressableAssets.ResourceLocators.IResourceLocator", "Unity.Addressables");
        Type providerInterface = FindType("UnityEngine.ResourceManagement.ResourceProviders.IResourceProvider", "Unity.ResourceManager");
        Type locationBaseType = FindType("UnityEngine.ResourceManagement.ResourceLocations.ResourceLocationBase", "Unity.ResourceManager");
        resourceLocationInterface = FindType("UnityEngine.ResourceManagement.ResourceLocations.IResourceLocation", "Unity.ResourceManager");
        providerBehaviourFlagsType = FindType("UnityEngine.ResourceManagement.ResourceProviders.ProviderBehaviourFlags", "Unity.ResourceManager");
        if (addressablesType == null || locatorInterface == null || providerInterface == null || locationBaseType == null || resourceLocationInterface == null)
            throw new InvalidOperationException("Unity Addressables runtime types are unavailable.");

        AssemblyBuilder assembly = AppDomain.CurrentDomain.DefineDynamicAssembly(new AssemblyName("NuclearExplorer.DevAddressables.Runtime"), AssemblyBuilderAccess.Run);
        ModuleBuilder module = assembly.DefineDynamicModule("Runtime");
        locationType = BuildLocationType(module, locationBaseType);
        object provider = BuildInterfaceImplementation(module, providerInterface, "NuclearExplorerDevProvider");
        object locator = BuildInterfaceImplementation(module, locatorInterface, "NuclearExplorerDevLocator");

        object resourceManager = addressablesType.GetProperty("ResourceManager", BindingFlags.Public | BindingFlags.Static)?.GetValue(null, null);
        object providers = resourceManager?.GetType().GetProperty("ResourceProviders", BindingFlags.Public | BindingFlags.Instance)?.GetValue(resourceManager, null);
        if (providers == null) throw new InvalidOperationException("Addressables ResourceProviders list is unavailable.");
        MethodInfo addProvider = providers.GetType().GetMethod("Add", new[] { providerInterface });
        if (addProvider == null) throw new MissingMethodException(providers.GetType().FullName, "Add(IResourceProvider)");
        addProvider.Invoke(providers, new[] { provider });
        MethodInfo addLocator = addressablesType.GetMethods(BindingFlags.Public | BindingFlags.Static)
            .FirstOrDefault(method =>
            {
                if (method.Name != "AddResourceLocator") return false;
                ParameterInfo[] parameters = method.GetParameters();
                return parameters.Length == 3 && parameters[0].ParameterType.IsInstanceOfType(locator) &&
                       parameters.Skip(1).All(parameter => parameter.IsOptional);
            });
        if (addLocator == null) throw new MissingMethodException(addressablesType.FullName, "AddResourceLocator");
        addLocator.Invoke(null, new object[] { locator, null, null });
        initialized = true;
    }

    private static Type FindType(string fullName, string assemblyName)
    {
        Type found = Type.GetType(fullName + ", " + assemblyName, false);
        if (found != null) return found;
        foreach (Assembly assembly in AppDomain.CurrentDomain.GetAssemblies())
            if ((found = assembly.GetType(fullName, false)) != null) return found;
        try { return Assembly.Load(assemblyName).GetType(fullName, false); }
        catch { return null; }
    }

    private static Type BuildLocationType(ModuleBuilder module, Type baseType)
    {
        TypeBuilder builder = module.DefineType("NuclearExplorerDevLocation", TypeAttributes.Public | TypeAttributes.Sealed, baseType);
        ConstructorInfo baseConstructor = baseType.GetConstructors(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)
            .FirstOrDefault(ctor =>
            {
                ParameterInfo[] args = ctor.GetParameters();
                return (args.Length == 4 || args.Length == 5) && args[0].ParameterType == typeof(string) && args[1].ParameterType == typeof(string) &&
                       args[2].ParameterType == typeof(string) && args[3].ParameterType == typeof(Type);
            });
        if (baseConstructor == null) throw new MissingMethodException(baseType.FullName, ".ctor(string,string,string,Type, ...)");
        Type[] parameters = baseConstructor.GetParameters().Select(parameter => parameter.ParameterType).ToArray();
        locationConstructorParameterCount = parameters.Length;
        ConstructorBuilder constructor = builder.DefineConstructor(MethodAttributes.Public, CallingConventions.Standard, parameters);
        ILGenerator il = constructor.GetILGenerator();
        il.Emit(OpCodes.Ldarg_0);
        for (int i = 0; i < parameters.Length; i++) il.Emit(OpCodes.Ldarg, i + 1);
        il.Emit(OpCodes.Call, baseConstructor);
        il.Emit(OpCodes.Ret);
        return builder.CreateType();
    }

    private static object BuildInterfaceImplementation(ModuleBuilder module, Type interfaceType, string typeName)
    {
        TypeBuilder builder = module.DefineType(typeName, TypeAttributes.Public | TypeAttributes.Sealed | TypeAttributes.Class);
        builder.AddInterfaceImplementation(interfaceType);
        builder.DefineDefaultConstructor(MethodAttributes.Public);
        foreach (MethodInfo method in interfaceType.GetMethods())
        {
            ParameterInfo[] parameters = method.GetParameters();
            Type[] parameterTypes = parameters.Select(parameter => parameter.ParameterType).ToArray();
            MethodBuilder implementation = builder.DefineMethod(method.Name,
                MethodAttributes.Public | MethodAttributes.Virtual | MethodAttributes.Final | MethodAttributes.HideBySig | MethodAttributes.NewSlot,
                method.ReturnType, parameterTypes);
            ILGenerator il = implementation.GetILGenerator();
            if (method.Name == "Locate")
                EmitLocate(il, method, parameters);
            else
                EmitBridgeCall(il, method, parameters, ResolveBridgeMethod(interfaceType, method));
            builder.DefineMethodOverride(implementation, method);
        }
        return Activator.CreateInstance(builder.CreateType());
    }

    private static MethodInfo ResolveBridgeMethod(Type interfaceType, MethodInfo method)
    {
        string bridgeName;
        Type[] parameterTypes;
        if (interfaceType.Name == "IResourceLocator")
        {
            bridgeName = method.Name == "get_LocatorId" ? nameof(BridgeLocatorId) : method.Name == "get_Keys" ? nameof(BridgeKeys) : nameof(BridgeCount);
            parameterTypes = Type.EmptyTypes;
        }
        else
        {
            bridgeName = method.Name == "get_ProviderId" ? nameof(BridgeProviderId) :
                method.Name == "get_BehaviourFlags" ? nameof(BridgeBehaviourFlags) :
                method.Name == "GetDefaultType" ? nameof(BridgeDefaultType) :
                method.Name == "CanProvide" ? nameof(BridgeCanProvide) :
                method.Name == "Provide" ? nameof(BridgeProvide) : nameof(BridgeRelease);
            parameterTypes = method.GetParameters().Select(parameter => parameter.ParameterType.IsValueType ? typeof(object) : typeof(object)).ToArray();
        }
        return typeof(DevAddressables).GetMethod(bridgeName, BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static, null, parameterTypes, null)
            ?? throw new MissingMethodException(typeof(DevAddressables).FullName, bridgeName);
    }

    private static void EmitBridgeCall(ILGenerator il, MethodInfo method, ParameterInfo[] parameters, MethodInfo bridge)
    {
        for (int i = 0; i < parameters.Length; i++)
        {
            il.Emit(OpCodes.Ldarg, i + 1);
            Type argType = parameters[i].ParameterType;
            if (argType.IsByRef) throw new NotSupportedException("Unexpected by-ref Addressables method parameter: " + method.Name);
            if (argType.IsValueType) il.Emit(OpCodes.Box, argType);
        }
        il.Emit(OpCodes.Call, bridge);
        if (method.ReturnType != typeof(void))
        {
            if (method.ReturnType.IsValueType) il.Emit(OpCodes.Unbox_Any, method.ReturnType);
            else il.Emit(OpCodes.Castclass, method.ReturnType);
        }
        il.Emit(OpCodes.Ret);
    }

    private static void EmitLocate(ILGenerator il, MethodInfo method, ParameterInfo[] parameters)
    {
        MethodInfo bridge = typeof(DevAddressables).GetMethod(nameof(BridgeLocate), BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static);
        LocalBuilder locations = il.DeclareLocal(typeof(object));
        LocalBuilder result = il.DeclareLocal(typeof(bool));
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Ldarg_2);
        il.Emit(OpCodes.Ldloca, locations);
        il.Emit(OpCodes.Call, bridge);
        il.Emit(OpCodes.Stloc, result);
        il.Emit(OpCodes.Ldarg_3);
        il.Emit(OpCodes.Ldloc, locations);
        il.Emit(OpCodes.Castclass, parameters[2].ParameterType.GetElementType());
        il.Emit(OpCodes.Stind_Ref);
        il.Emit(OpCodes.Ldloc, result);
        il.Emit(OpCodes.Ret);
    }

    public static string BridgeLocatorId() => "NuclearExplorer.DevAddressables";
    public static object BridgeKeys() => DevModLoader.GetAddressableGuids().Cast<object>().ToArray();
    public static int BridgeCount() => DevModLoader.GetAddressableGuids().Length;
    public static string BridgeProviderId() => ProviderId;
    public static object BridgeBehaviourFlags() => Enum.ToObject(providerBehaviourFlagsType, 0);
    public static Type BridgeDefaultType(object location) => location?.GetType().GetProperty("ResourceType")?.GetValue(location, null) as Type ?? typeof(UnityEngine.Object);
    public static bool BridgeCanProvide(object type, object location) => location != null && location.GetType() == locationType;
    public static void BridgeRelease(object location, object asset) { }

    public static bool BridgeLocate(object key, Type requestedType, out object locations)
    {
        locations = null;
        string guid = key as string;
        if (guid == null && key != null)
        {
            for (Type current = key.GetType(); current != null; current = current.BaseType)
            {
                if (current.FullName != "UnityEngine.AddressableAssets.AssetReference") continue;
                guid = current.GetProperty("AssetGUID", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)?.GetValue(key, null) as string;
                break;
            }
        }
        if (string.IsNullOrEmpty(guid) || !DevModLoader.TryGetAddressableAsset(guid, out UnityEngine.Object asset)) return false;
        if (requestedType != null && !requestedType.IsInstanceOfType(asset)) return false;
        var locationArguments = new object[locationConstructorParameterCount];
        locationArguments[0] = guid;
        locationArguments[1] = guid;
        locationArguments[2] = ProviderId;
        locationArguments[3] = asset.GetType();
        object location = Activator.CreateInstance(locationType, locationArguments);
        Type listType = typeof(List<>).MakeGenericType(resourceLocationInterface);
        IList list = (IList)Activator.CreateInstance(listType);
        list.Add(location);
        locations = list;
        return true;
    }

    public static void BridgeProvide(object handle)
    {
        object location = handle?.GetType().GetProperty("Location")?.GetValue(handle, null);
        string guid = location?.GetType().GetProperty("InternalId")?.GetValue(location, null) as string;
        bool found = DevModLoader.TryGetAddressableAsset(guid, out UnityEngine.Object asset);
        MethodInfo complete = handle?.GetType().GetMethods(BindingFlags.Instance | BindingFlags.Public)
            .FirstOrDefault(method => method.Name == "Complete" && method.GetParameters().Length == 3 && method.GetParameters()[0].ParameterType == typeof(object));
        complete?.Invoke(handle, new object[] { found ? asset : null, found, found ? null : new InvalidOperationException("Dev addressable was not found: " + guid) });
    }
}
#endif
