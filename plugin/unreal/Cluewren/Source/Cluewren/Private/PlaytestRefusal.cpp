#include "PlaytestRefusal.h"

#include "Dom/JsonObject.h"
#include "Interfaces/IPluginManager.h"
#include "Interfaces/IProjectManager.h"
#include "Misc/EngineVersionComparison.h"
#include "Misc/PackageName.h"
#include "Misc/Paths.h"
#include "PlaytestJson.h"
#include "ProjectDescriptor.h"
#include "UObject/Class.h"
#include "UObject/ObjectKey.h"
#include "UObject/Package.h"
#include "UObject/SoftObjectPtr.h"
#include "UObject/TextProperty.h"
#include "UObject/UnrealType.h"
#if !UE_VERSION_OLDER_THAN(5, 5, 0)
#include "UObject/StrProperty.h"
#endif

#if UE_VERSION_OLDER_THAN(5, 4, 0)
#define PLAYTEST_REFUSAL_INDEX(It) (*(It))
#else
#define PLAYTEST_REFUSAL_INDEX(It) (It)
#endif

namespace PlaytestRefusal
{
namespace
{
	const FName PlaySettings(TEXT("LevelEditorPlaySettings"));
	const FName PropertyName(TEXT("PropertyName"));
	constexpr int32 MaxDepth = 16;

	bool EditorPackage(const UPackage* Package)
	{
		return Package && Package->HasAnyPackageFlags(PKG_EditorOnly | PKG_Developer | PKG_UncookedOnly);
	}

	// What the engine's by-name property functions have in common, whichever library declares them and whatever they are
	// called: any object, and PropertyName. Some copy their value as the named property's type, not as the type it was
	// given in, which reads past a value of another type.
	bool ReachesPropertyByName(const UFunction* Function)
	{
		const FString Name = Function->GetName();
		if (Name.StartsWith(TEXT("Set")) && Name.EndsWith(TEXT("PropertyByName")))
		{
			return true;
		}
		bool bObject = false;
		bool bName = false;
		for (TFieldIterator<FProperty> It(Function); It && It->HasAnyPropertyFlags(CPF_Parm); ++It)
		{
			if (It->HasAnyPropertyFlags(CPF_ReturnParm))
			{
				continue;
			}
			const FObjectPropertyBase* Object = CastField<FObjectPropertyBase>(*It);
			bObject |= Object && Object->PropertyClass == UObject::StaticClass();
			bName |= It->GetFName() == PropertyName && (CastField<FNameProperty>(*It) || CastField<FStrProperty>(*It));
		}
		return bObject && bName;
	}

	// The game's own code stays in rc's reach, as its Blueprints do: a native class of one of the project's modules, or
	// of a plugin in the project's folder. An engine plugin's is the engine's.
	bool GamesOwn(const UClass* Owner)
	{
		if (!Owner->HasAnyClassFlags(CLASS_Native))
		{
			return true;
		}
		FString Module = Owner->GetPackage()->GetName();
		if (!Module.RemoveFromStart(TEXT("/Script/")))
		{
			return false;
		}
		const auto Named = [Name = FName(*Module)](const FModuleDescriptor& Each) { return Each.Name == Name; };
		const FProjectDescriptor* Project = IProjectManager::Get().GetCurrentProject();
		if (Project && Project->Modules.ContainsByPredicate(Named))
		{
			return true;
		}
		for (const TSharedRef<IPlugin>& Plugin : IPluginManager::Get().GetEnabledPlugins())
		{
			if (Plugin->GetLoadedFrom() == EPluginLoadedFrom::Project && Plugin->GetDescriptor().Modules.ContainsByPredicate(Named))
			{
				return true;
			}
		}
		return false;
	}

	// The settings objects that are no class's defaults and save themselves to the user's files, and the objects they
	// own: EnhancedInputUserSettings keeps the user's key bindings in its key profiles.
	bool KeepsSettings(const UObject* Object)
	{
		static const TSet<FName> Names = {TEXT("GameUserSettings"), TEXT("EnhancedInputUserSettings")};
		for (const UObject* Each = Object; Each; Each = Each->GetOuter())
		{
			for (const UClass* C = Each->GetClass(); C; C = C->GetSuperClass())
			{
				if (Names.Contains(C->GetFName()))
				{
					return true;
				}
			}
		}
		return false;
	}

	bool HoldsLongText(const FProperty* Property, const void* ValuePtr, int32 Depth)
	{
		if (Depth > MaxDepth)
		{
			return true;
		}
		if (const FStrProperty* Str = CastField<FStrProperty>(Property))
		{
			return !PlaytestJson::FitsName(Str->GetPropertyValue(ValuePtr));
		}
		if (const FStructProperty* Struct = CastField<FStructProperty>(Property))
		{
			for (TFieldIterator<FProperty> It(Struct->Struct); It; ++It)
			{
				for (int32 i = 0; i < It->ArrayDim; ++i)
				{
					if (HoldsLongText(*It, It->ContainerPtrToValuePtr<void>(ValuePtr, i), Depth + 1))
					{
						return true;
					}
				}
			}
			return false;
		}
		if (const FArrayProperty* Array = CastField<FArrayProperty>(Property))
		{
			FScriptArrayHelper Helper(Array, ValuePtr);
			for (int32 i = 0; i < Helper.Num(); ++i)
			{
				if (HoldsLongText(Array->Inner, Helper.GetRawPtr(i), Depth + 1))
				{
					return true;
				}
			}
			return false;
		}
		if (const FSetProperty* Set = CastField<FSetProperty>(Property))
		{
			FScriptSetHelper Helper(Set, ValuePtr);
			for (FScriptSetHelper::FIterator It(Helper); It; ++It)
			{
				if (HoldsLongText(Set->ElementProp, Helper.GetElementPtr(PLAYTEST_REFUSAL_INDEX(It)), Depth + 1))
				{
					return true;
				}
			}
			return false;
		}
		if (const FMapProperty* Map = CastField<FMapProperty>(Property))
		{
			FScriptMapHelper Helper(Map, ValuePtr);
			for (FScriptMapHelper::FIterator It(Helper); It; ++It)
			{
				if (HoldsLongText(Map->KeyProp, Helper.GetKeyPtr(PLAYTEST_REFUSAL_INDEX(It)), Depth + 1)
					|| HoldsLongText(Map->ValueProp, Helper.GetValuePtr(PLAYTEST_REFUSAL_INDEX(It)), Depth + 1))
				{
					return true;
				}
			}
		}
		return false;
	}

	bool CarriesName(const FProperty* Property, int32 Depth)
	{
		if (Depth > MaxDepth || CastField<FNameProperty>(Property) || CastField<FSoftObjectProperty>(Property))
		{
			return true;
		}
		if (const FStructProperty* Struct = CastField<FStructProperty>(Property))
		{
			for (TFieldIterator<FProperty> It(Struct->Struct); It; ++It)
			{
				if (CarriesName(*It, Depth + 1))
				{
					return true;
				}
			}
			return false;
		}
		if (const FArrayProperty* Array = CastField<FArrayProperty>(Property))
		{
			return CarriesName(Array->Inner, Depth + 1);
		}
		if (const FSetProperty* Set = CastField<FSetProperty>(Property))
		{
			return CarriesName(Set->ElementProp, Depth + 1);
		}
		if (const FMapProperty* Map = CastField<FMapProperty>(Property))
		{
			return CarriesName(Map->KeyProp, Depth + 1) || CarriesName(Map->ValueProp, Depth + 1);
		}
		return false;
	}

	// InVariableName, ButtonKey, PackagePath, InCPPType: the word ends where the next one begins, so that Filename and
	// Keyboard are no names.
	bool NamedAsName(const FString& Param)
	{
		static const TCHAR* const Words[] = {TEXT("Name"), TEXT("Key"), TEXT("Tag"), TEXT("Path"), TEXT("Type"), TEXT("Class"),
			TEXT("Label")};
		for (const TCHAR* Word : Words)
		{
			const int32 Length = FCString::Strlen(Word);
			for (int32 At = Param.Find(Word, ESearchCase::CaseSensitive); At != INDEX_NONE;
				At = Param.Find(Word, ESearchCase::CaseSensitive, ESearchDir::FromStart, At + 1))
			{
				if (At + Length == Param.Len() || !FChar::IsLower(Param[At + Length]))
				{
					return true;
				}
			}
		}
		return false;
	}

	FString RefusedText(const FString& Text)
	{
		if (DataPath(Text))
		{
			return FString::Printf(TEXT("%s is refused: nothing under .cluewren is opened for rc"), *Text);
		}
		return FString();
	}

	FString Walk(const FProperty* Property, const void* ValuePtr, int32 Depth);

	FString WalkElements(const FProperty* Property, const void* ValuePtr, int32 Depth)
	{
		for (int32 i = 0; i < Property->ArrayDim; ++i)
		{
			const FString Why = Walk(Property, static_cast<const uint8*>(ValuePtr) + i * Property->GetElementSize(), Depth);
			if (!Why.IsEmpty())
			{
				return Why;
			}
		}
		return FString();
	}

	const TCHAR* TooDeep = TEXT("A value nested more than 16 deep is refused: rc can't check it");

	FString Walk(const FProperty* Property, const void* ValuePtr, int32 Depth)
	{
		if (Depth > MaxDepth)
		{
			return TooDeep;
		}
		if (!Property || !ValuePtr)
		{
			return FString();
		}
		if (const FSoftObjectProperty* Soft = CastField<FSoftObjectProperty>(Property))
		{
			const FSoftObjectPtr& Ptr = *static_cast<const FSoftObjectPtr*>(ValuePtr);
			const FString Why = RefusedText(Ptr.ToSoftObjectPath().ToString());
			return Why.IsEmpty() ? Refused(Ptr.Get(), NAME_None, EOp::Argument) : Why;
		}
		if (const FObjectPropertyBase* Object = CastField<FObjectPropertyBase>(Property))
		{
			return Refused(Object->GetObjectPropertyValue(ValuePtr), NAME_None, EOp::Argument);
		}
		if (CastField<FInterfaceProperty>(Property))
		{
			return Refused(static_cast<const FScriptInterface*>(ValuePtr)->GetObject(), NAME_None, EOp::Argument);
		}
		if (const FDelegateProperty* Delegate = CastField<FDelegateProperty>(Property))
		{
			if (Delegate->GetPropertyValuePtr(ValuePtr)->IsBound())
			{
				return FString::Printf(TEXT("%s is refused: rc doesn't bind a delegate, which calls a function by name"), *Property->GetName());
			}
			return FString();
		}
		if (const FMulticastDelegateProperty* Multicast = CastField<FMulticastDelegateProperty>(Property))
		{
			const FMulticastScriptDelegate* Bound = Multicast->GetMulticastDelegate(ValuePtr);
			if (Bound && Bound->IsBound())
			{
				return FString::Printf(TEXT("%s is refused: rc doesn't bind a delegate, which calls a function by name"), *Property->GetName());
			}
			return FString();
		}
		if (const FStrProperty* Str = CastField<FStrProperty>(Property))
		{
			return RefusedText(Str->GetPropertyValue(ValuePtr));
		}
		if (const FNameProperty* Name = CastField<FNameProperty>(Property))
		{
			return RefusedText(Name->GetPropertyValue(ValuePtr).ToString());
		}
		if (const FTextProperty* Text = CastField<FTextProperty>(Property))
		{
			return RefusedText(Text->GetPropertyValue(ValuePtr).ToString());
		}
		if (const FStructProperty* Struct = CastField<FStructProperty>(Property))
		{
			for (TFieldIterator<FProperty> It(Struct->Struct); It; ++It)
			{
				const FString Why = WalkElements(*It, It->ContainerPtrToValuePtr<void>(ValuePtr), Depth + 1);
				if (!Why.IsEmpty())
				{
					return Why;
				}
			}
			return FString();
		}
		if (const FArrayProperty* Array = CastField<FArrayProperty>(Property))
		{
			FScriptArrayHelper Helper(Array, ValuePtr);
			for (int32 i = 0; i < Helper.Num(); ++i)
			{
				const FString Why = Walk(Array->Inner, Helper.GetRawPtr(i), Depth + 1);
				if (!Why.IsEmpty())
				{
					return Why;
				}
			}
			return FString();
		}
		if (const FSetProperty* Set = CastField<FSetProperty>(Property))
		{
			FScriptSetHelper Helper(Set, ValuePtr);
			for (FScriptSetHelper::FIterator It(Helper); It; ++It)
			{
				const FString Why = Walk(Set->ElementProp, Helper.GetElementPtr(PLAYTEST_REFUSAL_INDEX(It)), Depth + 1);
				if (!Why.IsEmpty())
				{
					return Why;
				}
			}
			return FString();
		}
		if (const FMapProperty* Map = CastField<FMapProperty>(Property))
		{
			FScriptMapHelper Helper(Map, ValuePtr);
			for (FScriptMapHelper::FIterator It(Helper); It; ++It)
			{
				FString Why = Walk(Map->KeyProp, Helper.GetKeyPtr(PLAYTEST_REFUSAL_INDEX(It)), Depth + 1);
				if (Why.IsEmpty())
				{
					Why = Walk(Map->ValueProp, Helper.GetValuePtr(PLAYTEST_REFUSAL_INDEX(It)), Depth + 1);
				}
				if (!Why.IsEmpty())
				{
					return Why;
				}
			}
		}
		return FString();
	}
}

const TSet<FName>& RefusedClasses()
{
	static const TSet<FName> Names = {
		TEXT("PythonScriptLibrary"),
		TEXT("BlueprintFileUtilsBPLibrary"),
		TEXT("BlueprintPathsLibrary"),
		TEXT("AsyncActionHandleSaveGame"),
		TEXT("AssetTagsSubsystem"),
		TEXT("AutomationUtilsBlueprintLibrary"),
		TEXT("GLTFExporter"),
		TEXT("ImageWriteBlueprintLibrary"),
		TEXT("TraceUtilLibrary"),
		TEXT("TakeRecorderSubsystem"),
		TEXT("TakeMetaData"),
		TEXT("TmvMediaPlayerFrameProducer"),
		TEXT("AsyncTaskDownloadImage"),
		TEXT("TwitterIntegrationBase"),
		TEXT("MobilePatchingLibrary"),
		TEXT("ConsoleVariablesAsset"),
		TEXT("BuildPatchManifest"),
		// By name as well as by its package: its module was the editor's in 5.8 and is a runtime one in 5.9.
		TEXT("ToolsetRegistry"),
	};
	return Names;
}

const TMap<FName, TSet<FName>>& RefusedProperties()
{
	static const TMap<FName, TSet<FName>> Properties = {
		{TEXT("FileMediaSource"), {TEXT("FilePath")}},
		{TEXT("ImgMediaSource"), {TEXT("SequencePath")}},
		{TEXT("StreamMediaSource"), {TEXT("StreamUrl")}},
		{TEXT("Engine"), {TEXT("GameScreenshotSaveDirectory")}},
		{TEXT("AssetExportTask"), {TEXT("Filename")}},
		{TEXT("DNAAsset"), {TEXT("DnaFileName")}},
		{TEXT("VolumeCache"), {TEXT("FilePath")}},
		{TEXT("PCGExportSelectedAttributesSettings"), {TEXT("FileName"), TEXT("Path")}},
		{TEXT("PCGSaveDataViewSettings"), {TEXT("FilePath")}},
		{TEXT("LandscapeProxy"), {TEXT("ReimportHeightmapFilePath")}},
		{TEXT("BrushBuilder"), {TEXT("BitmapFilename")}},
		{TEXT("OpenColorIOConfiguration"), {TEXT("ConfigurationFile")}},
		{TEXT("GameplayTagsList"), {TEXT("ConfigFileName")}},
		{TEXT("RestrictedGameplayTagsList"), {TEXT("ConfigFileName")}},
		{TEXT("MassEntitySettings"), {TEXT("DumpDependencyGraphFileName")}},
		{TEXT("AndroidRuntimeSettings"), {TEXT("MaliGraphicsDebuggerPath")}},
	};
	return Properties;
}

const TArray<FString>& RefusedPackages()
{
	static const TArray<FString> Prefixes = {TEXT("/Script/Interchange"), TEXT("/Script/HttpBlueprint"), TEXT("/Script/WebBrowser"),
		TEXT("/Script/OnlineSubsystem"), TEXT("/Script/AudioCapture"), TEXT("/Script/MovieSceneCapture"), TEXT("/Script/TakeRecorder"),
		TEXT("/Script/TakeTrackRecorders"), TEXT("/Script/MovieRenderPipeline"), TEXT("/Script/TextureGraph")};
	return Prefixes;
}

const TMap<FName, TSet<FName>>& RefusedFunctions()
{
	static const TMap<FName, TSet<FName>> Functions = {
		{TEXT("KismetSystemLibrary"), {TEXT("ExecuteConsoleCommand"), TEXT("LaunchURL"), TEXT("LaunchExternalUrl"), TEXT("QuitEditor"),
#if !UE_VERSION_OLDER_THAN(5, 9, 0)
			TEXT("ClipboardCopy"), TEXT("ClipboardPaste"),
#endif
			TEXT("GetCommandLine"), TEXT("GetDeviceId"), TEXT("GetUniqueDeviceId"), TEXT("K2_SetTimer"), TEXT("K2_SetTimerForNextTick")}},
		{TEXT("GameplayStatics"), {TEXT("OpenLevel"), TEXT("OpenLevelBySoftObjectPtr"), TEXT("SaveGameToSlot"), TEXT("LoadGameFromSlot"),
			TEXT("DeleteGameInSlot"), TEXT("DoesSaveGameExist")}},
		{TEXT("PlayerController"), {TEXT("ClientTravel"), TEXT("ClientTravelInternal"), TEXT("LocalTravel"), TEXT("SwitchLevel"),
			TEXT("SendToConsole"), TEXT("TestServerLevelVisibilityChange")}},
		{TEXT("PlayerInput"), {TEXT("SetBind")}},
		{TEXT("CheatManager"), {TEXT("CheatScript")}},
		{TEXT("KismetRenderingLibrary"), {TEXT("ExportRenderTarget"), TEXT("ExportTexture2D"), TEXT("ImportFileAsTexture2D")}},
		{TEXT("KismetStringTableLibrary"), {TEXT("ExportTableToCSVFile"), TEXT("ImportTableFromCSVFile")}},
		{TEXT("DataTableFunctionLibrary"), {TEXT("ExportDataTableToCSVFile"), TEXT("ExportDataTableToJSONFile"),
			TEXT("FillDataTableFromCSVFile"), TEXT("FillDataTableFromJSONFile")}},
		{TEXT("SoundSubmix"), {TEXT("StopRecordingOutput")}},
		{TEXT("AudioMixerBlueprintLibrary"), {TEXT("StopRecordingOutput")}},
		{TEXT("MediaPlayer"), {TEXT("OpenFile"), TEXT("OpenUrl")}},
		{TEXT("MediaPlaylist"), {TEXT("AddFile"), TEXT("AddUrl")}},
		{TEXT("MediaPlateComponent"), {TEXT("SelectExternalMedia")}},
		{TEXT("FileMediaSource"), {TEXT("SetFilePath")}},
		{TEXT("ImgMediaSource"), {TEXT("SetSequencePath"), TEXT("SetTokenizedSequencePath")}},
		{TEXT("GroomBlueprintLibrary"), {TEXT("CreateNewGroomBindingAssetWithPath"), TEXT("CreateNewGeometryCacheGroomBindingAssetWithPath")}},
		{TEXT("ControlRigReplay"), {TEXT("CreateNewAsset")}},
		{TEXT("Variant"), {TEXT("SetThumbnailFromFile")}},
		{TEXT("VariantSet"), {TEXT("SetThumbnailFromFile")}},
		{TEXT("OpenColorIOConfiguration"), {TEXT("SetConfigurationFile")}},
	};
	return Functions;
}

namespace
{
	FString DecideClass(const UClass* Class)
	{
		for (const UClass* C = Class; C; C = C->GetSuperClass())
		{
			// Python toolsets can publish native-looking functions outside editor-only script packages.
			if (C->GetClass()->GetFName() == TEXT("PythonGeneratedClass"))
			{
				return TEXT("rc doesn't call editor Python tools");
			}
			if (C->GetFName() == PlaySettings)
			{
				return TEXT("LevelEditorPlaySettings is refused: the editor's Play settings (net mode, clients...) are the user's "
					"and aren't changed by a run, the game is played as it is set up. If a setting stands in the way, say so in "
					"the report");
			}
		}
		// A Blueprint class has no module of its own: its nearest native ancestor's decides.
		const UClass* Native = Class;
		while (Native && !Native->HasAnyClassFlags(CLASS_Native))
		{
			Native = Native->GetSuperClass();
		}
		const FString Module = Native ? Native->GetPackage()->GetName() : FString();
		// By their whole name: as a prefix, one of these would take a game's module whose name only begins with it.
		static const TSet<FString> Packages = {TEXT("/Script/ToolsetRegistry")};
		if (Packages.Contains(Module)
			|| RefusedPackages().ContainsByPredicate([&Module](const FString& Prefix) { return Module.StartsWith(Prefix); }))
		{
			return FString::Printf(TEXT("%s is refused: rc doesn't reach files, the network, processes or code through it"),
				*Class->GetName());
		}
		if (Native && EditorPackage(Native->GetPackage()))
		{
			return FString::Printf(TEXT("%s is refused: the editor's own modules (%s) are out of rc's reach"), *Class->GetName(),
				*Native->GetPackage()->GetName());
		}
		for (const UClass* C = Class; C; C = C->GetSuperClass())
		{
			if (RefusedClasses().Contains(C->GetFName()))
			{
				return FString::Printf(TEXT("%s is refused: rc doesn't reach files, the network, processes or code through it"),
					*Class->GetName());
			}
		}
		return FString();
	}

	FString DecideCall(const UClass* Class, FName Member, const UFunction* Function)
	{
		for (const UClass* C = Class; C; C = C->GetSuperClass())
		{
			const TSet<FName>* Functions = RefusedFunctions().Find(C->GetFName());
			if (Functions && Functions->Contains(Member))
			{
				return FString::Printf(TEXT("%s.%s is refused: rc doesn't reach processes, URLs, files, the network, the host, "
					"console commands or calls by name through it"), *C->GetName(), *Member.ToString());
			}
		}
		// By what the function is, so that no list has to name it. The names above stay for the functions that pass this.
		const UClass* Owner = Function ? Function->GetOwnerClass() : nullptr;
		if (!Owner)
		{
			return FString();
		}
		// A class is judged by its own module alone, so a native class of another module would bring into reach the
		// functions it inherits from a class of a refused one: an inherited function is judged by the class declaring it.
		if (Owner != Class)
		{
			const FString Inherited = DecideClass(Owner);
			if (!Inherited.IsEmpty())
			{
				return Inherited;
			}
		}
		const TCHAR* Why = nullptr;
		if (ReachesPropertyByName(Function))
		{
			Why = TEXT("it reaches a property of any object by its name: read or write the property with rc itself");
		}
		else if (Function->HasAnyFunctionFlags(FUNC_Exec))
		{
			Why = TEXT("it is a console command of the engine's, and rc runs none");
		}
		else if (Function->HasAnyFunctionFlags(FUNC_Net))
		{
			Why = TEXT("it is a remote procedure call of the engine's, and rc doesn't reach the network");
		}
		else if (!Function->HasAnyFunctionFlags(FUNC_BlueprintCallable | FUNC_BlueprintPure))
		{
			Why = TEXT("the engine doesn't let Blueprints call it, and rc calls what they can and the game's own functions");
		}
		if (!Why || GamesOwn(Owner))
		{
			return FString();
		}
		return FString::Printf(TEXT("%s.%s is refused: %s"), *Owner->GetName(), *Member.ToString(), Why);
	}

	// A function called on a settings object that is neither static nor a getter changes the settings, or saves them.
	FString DecideSettingsCall(const UClass* Class, FName Member, const UFunction* Function)
	{
		if (!Function || Function->HasAnyFunctionFlags(FUNC_Static | FUNC_Const | FUNC_BlueprintPure))
		{
			return FString();
		}
		return FString::Printf(TEXT("Calling %s on %s is refused: rc doesn't change the project's or the user's settings, and "
			"a class's defaults are its settings"), *Member.ToString(), *Class->GetName());
	}

	FString DecideWrite(const UClass* Class, FName Member)
	{
		for (const UClass* C = Class; C; C = C->GetSuperClass())
		{
			const TSet<FName>* Properties = RefusedProperties().Find(C->GetFName());
			if (Properties && Properties->Contains(Member))
			{
				return FString::Printf(TEXT("Writing %s.%s is refused: it names a file or URL the engine opens"), *C->GetName(),
					*Member.ToString());
			}
		}
		return FString();
	}
}

FString Refused(const UObject* Object, FName Member, EOp Op)
{
	if (!Object)
	{
		return FString();
	}
	const UClass* AsClass = Cast<UClass>(Object);
	const UClass* Class = AsClass ? AsClass : Object->GetClass();
	if (EditorPackage(Cast<UPackage>(Object)))
	{
		return FString::Printf(TEXT("%s is refused: the editor's own modules are out of rc's reach"), *Object->GetName());
	}
	// Decided once per class and per function, rc reads being on the harness's tick path. FObjectKey, not a pointer: a
	// Blueprint class recompiled at the same address is another key. A call is keyed by the function it would run as
	// well: compiling a Blueprint in the editor keeps its class object and makes its functions anew.
	using FCallKey = TTuple<FObjectKey, FObjectKey, FName>;
	static TMap<FObjectKey, FString> Classes;
	static TMap<FCallKey, FString> Calls;
	static TMap<TPair<FObjectKey, FName>, FString> Writes;
	const FObjectKey Key(Class);
	const FString* ClassWhy = Classes.Find(Key);
	if (!ClassWhy)
	{
		ClassWhy = &Classes.Add(Key, DecideClass(Class));
	}
	if (!ClassWhy->IsEmpty())
	{
		return *ClassWhy;
	}
	const UFunction* Function = Op == EOp::Call && !Member.IsNone() ? Class->FindFunctionByName(Member) : nullptr;
	const FCallKey CallKey(Key, FObjectKey(Function), Member);
	if (Op == EOp::Call && !Member.IsNone())
	{
		const FString* CallWhy = Calls.Find(CallKey);
		if (!CallWhy)
		{
			CallWhy = &Calls.Add(CallKey, DecideCall(Class, Member, Function));
		}
		if (!CallWhy->IsEmpty())
		{
			return *CallWhy;
		}
	}
	if ((Op == EOp::Read || Op == EOp::Write) && !Member.IsNone())
	{
		// A property, found as rc finds it, is judged as a call is: by the class declaring it. Kept by that class and not
		// by the name asked for, of which harness code can make up any number.
		const FProperty* Property = PlaytestJson::FindProperty(Class, Member.ToString());
		const UClass* Owner = Property ? Property->GetOwnerClass() : nullptr;
		if (Owner && Owner != Class)
		{
			const FObjectKey OwnerKey(Owner);
			const FString* OwnerWhy = Classes.Find(OwnerKey);
			if (!OwnerWhy)
			{
				OwnerWhy = &Classes.Add(OwnerKey, DecideClass(Owner));
			}
			if (!OwnerWhy->IsEmpty())
			{
				return *OwnerWhy;
			}
		}
	}
	if (Op == EOp::Write && !Member.IsNone())
	{
		const TPair<FObjectKey, FName> WriteKey(Key, Member);
		const FString* WriteWhy = Writes.Find(WriteKey);
		if (!WriteWhy)
		{
			WriteWhy = &Writes.Add(WriteKey, DecideWrite(Class, Member));
		}
		if (!WriteWhy->IsEmpty())
		{
			return *WriteWhy;
		}
	}
	// The project's and the editor's settings live on their classes' defaults: Godot's ProjectSettings and Unity's
	// PlayerSettings are as far out of reach.
	if (AsClass || !((Object->HasAnyFlags(RF_ClassDefaultObject) && Class->HasAnyClassFlags(CLASS_Config)) || KeepsSettings(Object)))
	{
		return FString();
	}
	if (Op == EOp::Write)
	{
		return FString::Printf(TEXT("Writing %s on %s is refused: rc doesn't change the project's settings"), *Member.ToString(),
			*Class->GetName());
	}
	if (Op == EOp::Call && !Member.IsNone())
	{
		static TMap<FCallKey, FString> SettingsCalls;
		const FString* CallWhy = SettingsCalls.Find(CallKey);
		if (!CallWhy)
		{
			CallWhy = &SettingsCalls.Add(CallKey, DecideSettingsCall(Class, Member, Function));
		}
		return *CallWhy;
	}
	return FString();
}

FString RefusedValue(const FProperty* Property, const void* ValuePtr)
{
	return Property ? WalkElements(Property, ValuePtr, 0) : FString();
}

FString RefusedNames(const UFunction* Function, const void* Parms)
{
	// LoadLevelInstance makes a package's name of it, behind a slash of its own: a second one ends the process.
	const FStrProperty* Instance = CastField<FStrProperty>(Function->FindPropertyByName(TEXT("OptionalLevelNameOverride")));
	if (Instance && !GamesOwn(Function->GetOwnerClass()))
	{
		const FString& Name = Instance->GetPropertyValue_InContainer(Parms);
		if (Name.StartsWith(TEXT("/")) || Name.Contains(TEXT("//")))
		{
			return FString::Printf(TEXT("%s.%s is refused with %s in %s: a level's name has no slash in front and no double one"),
				*Function->GetOwnerClass()->GetName(), *Function->GetName(), *Name, *Instance->GetName());
		}
	}
	const FProperty* Long = nullptr;
	const FProperty* Named = nullptr;
	for (TFieldIterator<FProperty> It(Function); It && It->HasAnyPropertyFlags(CPF_Parm); ++It)
	{
		if (It->HasAnyPropertyFlags(CPF_ReturnParm) || !HoldsLongText(*It, It->ContainerPtrToValuePtr<void>(Parms), 0))
		{
			continue;
		}
		if (!Long)
		{
			Long = *It;
		}
		if (!Named && NamedAsName(It->GetName()))
		{
			Named = *It;
		}
	}
	const UClass* Owner = Long ? Function->GetOwnerClass() : nullptr;
	if (!Owner || GamesOwn(Owner))
	{
		return FString();
	}
	// Whatever the parameter is called, a function that answers with a name made it from the text it was given.
	for (TFieldIterator<FProperty> It(Function); It && It->HasAnyPropertyFlags(CPF_Parm) && !Named; ++It)
	{
		const bool bOut = It->HasAnyPropertyFlags(CPF_ReturnParm)
			|| (It->HasAnyPropertyFlags(CPF_OutParm) && !It->HasAnyPropertyFlags(CPF_ConstParm));
		Named = bOut && CarriesName(*It, 0) ? Long : nullptr;
	}
	if (!Named)
	{
		return FString();
	}
	return FString::Printf(TEXT("%s.%s is refused with %d characters or more in %s: the engine makes a name of it, and a name "
		"has fewer"), *Owner->GetName(), *Function->GetName(), NAME_SIZE, *Named->GetName());
}

namespace
{
	// Windows drops dots and spaces from the end of a name, and name:stream or name::$INDEX_ALLOCATION opens the folder itself.
	// A drive spec in front ("C:.cluewren") names that drive's current folder.
	bool NamesData(FString Segment)
	{
		if (Segment.Len() >= 2 && Segment[0] < 128 && FChar::IsAlpha(Segment[0]) && Segment[1] == TEXT(':'))
		{
			Segment.RightChopInline(2);
		}
		int32 Colon = INDEX_NONE;
		if (Segment.FindChar(TEXT(':'), Colon))
		{
			Segment.LeftInline(Colon);
		}
		while (Segment.EndsWith(TEXT(".")) || Segment.EndsWith(TEXT(" ")))
		{
			Segment.LeftChopInline(1);
		}
		if (Segment.Equals(TEXT(".cluewren"), ESearchCase::IgnoreCase))
		{
			return true;
		}
		// Any 8.3 name Windows could give the folder (CLUEWR~1 to ~4, then CL, four hex digits and ~N), without asking which
		// one it gave: a few other names of that shape are refused too.
		int32 Tilde = INDEX_NONE;
		if (Segment.Len() > 8 || Segment.Contains(TEXT(".")) || !Segment.StartsWith(TEXT("CL"), ESearchCase::IgnoreCase)
			|| !Segment.FindLastChar(TEXT('~'), Tilde) || Tilde + 1 >= Segment.Len())
		{
			return false;
		}
		for (int32 i = Tilde + 1; i < Segment.Len(); ++i)
		{
			if (Segment[i] < TEXT('0') || Segment[i] > TEXT('9'))
			{
				return false;
			}
		}
		return true;
	}

	int32 HexValue(ANSICHAR C)
	{
		if (C >= '0' && C <= '9')
		{
			return C - '0';
		}
		if (C >= 'a' && C <= 'f')
		{
			return C - 'a' + 10;
		}
		return C >= 'A' && C <= 'F' ? C - 'A' + 10 : -1;
	}

	// %00 stays as written: a NUL would end the decoded text before a segment after it.
	FString PercentDecoded(const FString& Text)
	{
		const FTCHARToUTF8 Utf8(*Text);
		const ANSICHAR* In = Utf8.Get();
		TArray<ANSICHAR> Out;
		Out.Reserve(Utf8.Length());
		for (int32 i = 0; i < Utf8.Length(); ++i)
		{
			const int32 High = In[i] == '%' && i + 2 < Utf8.Length() ? HexValue(In[i + 1]) : -1;
			const int32 Low = High >= 0 ? HexValue(In[i + 2]) : -1;
			if (Low >= 0 && High * 16 + Low != 0)
			{
				Out.Add((ANSICHAR)(High * 16 + Low));
				i += 2;
			}
			else
			{
				Out.Add(In[i]);
			}
		}
		const FUTF8ToTCHAR Decoded(Out.GetData(), Out.Num());
		return FString(Decoded.Length(), Decoded.Get());
	}

	bool Names(const FString& Text)
	{
		for (const FString& Form : {Text, Text.Contains(TEXT("%")) ? PercentDecoded(Text) : FString()})
		{
			TArray<FString> Segments;
			Form.Replace(TEXT("\\"), TEXT("/")).ParseIntoArray(Segments, TEXT("/"));
			for (const FString& Segment : Segments)
			{
				if (NamesData(Segment))
				{
					return true;
				}
			}
		}
		return false;
	}

	// By the names in the text alone, whatever comes before them: nothing the string names is opened, so no other name of
	// the project's root and no share or device behind it is reached by the check.
	bool DecidePath(const FString& Path)
	{
		FString Clean = Path.TrimStartAndEnd().Replace(TEXT("\\"), TEXT("/"));
		int32 Quote = INDEX_NONE;
		if (Clean.FindChar(TEXT('\''), Quote) && Clean.EndsWith(TEXT("'")))
		{
			Clean = Clean.Mid(Quote + 1, Clean.Len() - Quote - 2);
		}
		if (Names(Path) || Names(Clean))
		{
			return true;
		}
		if (Clean.StartsWith(TEXT("/")) && !Clean.StartsWith(TEXT("//")))
		{
			// A package path walks out of its mount point only with .. or . parts, which no package name has.
			if (Clean.Contains(TEXT("/../")) || Clean.Contains(TEXT("/./")) || Clean.EndsWith(TEXT("/..")))
			{
				return true;
			}
			FString Filename;
			if (FPackageName::TryConvertLongPackageNameToFilename(FPackageName::ObjectPathToPackageName(Clean), Filename))
			{
				return Names(Filename);
			}
		}
		return false;
	}
}

FString RefusedJson(const TSharedPtr<FJsonValue>& Json, int32 Depth)
{
	if (Depth > MaxDepth)
	{
		return TooDeep;
	}
	if (!Json.IsValid())
	{
		return FString();
	}
	FString Text;
	if (Json->TryGetString(Text))
	{
		return RefusedText(Text);
	}
	const TArray<TSharedPtr<FJsonValue>>* Items = nullptr;
	if (Json->TryGetArray(Items))
	{
		for (const TSharedPtr<FJsonValue>& Item : *Items)
		{
			const FString Why = RefusedJson(Item, Depth + 1);
			if (!Why.IsEmpty())
			{
				return Why;
			}
		}
		return FString();
	}
	const TSharedPtr<FJsonObject>* Object = nullptr;
	if (Json->TryGetObject(Object) && Object && Object->IsValid())
	{
		for (const TPair<FString, TSharedPtr<FJsonValue>>& Pair : (*Object)->Values)
		{
			const FString Why = RefusedJson(Pair.Value, Depth + 1);
			if (!Why.IsEmpty())
			{
				return Why;
			}
		}
	}
	return FString();
}

bool DataPath(const FString& Path)
{
	// Object paths repeat tick after tick; the cap keeps a harness that names fresh strings from growing it without end.
	static TMap<FString, bool> Known;
	if (const bool* Found = Known.Find(Path))
	{
		return *Found;
	}
	if (Known.Num() > 4096)
	{
		Known.Reset();
	}
	return Known.Add(Path, DecidePath(Path));
}
}
