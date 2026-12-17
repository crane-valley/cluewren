// rc's refusals by category (docs/adr/0014), in the editor: Automation RunTests Cluewren.Rc
#include "Misc/AutomationTest.h"

#if WITH_DEV_AUTOMATION_TESTS

#include "HAL/FileManager.h"
#include "PlaytestInternal.h"
#include "PlaytestJson.h"
#include "PlaytestLevels.h"
#include "PlaytestRefusal.h"
#include "PlaytestSubsystem.h"
#include "Misc/EngineVersionComparison.h"
#include "Misc/Paths.h"
#include "UObject/Class.h"
#include "UObject/Package.h"
#if !UE_VERSION_OLDER_THAN(5, 5, 0)
#include "UObject/StrProperty.h"
#endif
#include "UObject/StructOnScope.h"
#include "UObject/TextProperty.h"
#include "UObject/UObjectIterator.h"
#include "UObject/UnrealType.h"

#include "Windows/AllowWindowsPlatformTypes.h"
#include "Windows/WindowsHWrapper.h"
#include "Windows/HideWindowsPlatformTypes.h"

namespace
{
	using PlaytestRefusal::EOp;

	bool PathLike(const FString& Name)
	{
		static const TSet<FString> Words = {TEXT("path"), TEXT("paths"), TEXT("file"), TEXT("files"), TEXT("filename"),
			TEXT("dir"), TEXT("directory"), TEXT("folder"), TEXT("url"), TEXT("uri"), TEXT("address"), TEXT("host"),
			TEXT("hostname"), TEXT("command"), TEXT("cmd"), TEXT("exec"), TEXT("script"), TEXT("ip")};
		FString Word;
		for (int32 i = 0; i <= Name.Len(); ++i)
		{
			const bool bEnd = i == Name.Len() || Name[i] == TEXT('_')
				|| (i > 0 && FChar::IsUpper(Name[i]) && !FChar::IsUpper(Name[i - 1]));
			if (bEnd && !Word.IsEmpty())
			{
				if (Words.Contains(Word.ToLower()))
				{
					return true;
				}
				Word.Reset();
			}
			if (i < Name.Len() && Name[i] != TEXT('_'))
			{
				Word.AppendChar(Name[i]);
			}
		}
		return false;
	}

	bool StringLike(const FProperty* Property)
	{
		return CastField<FStrProperty>(Property) || CastField<FNameProperty>(Property) || CastField<FTextProperty>(Property);
	}

	// Stands in for a native class of another module: the test project has no classes of its own to derive from an
	// engine class (eng/test-plugins.ps1). Never instantiated, rc is only asked about it.
	UClass* NativeClass(UObject* Outer, UClass* Super)
	{
		UClass* Made = NewObject<UClass>(Outer, NAME_None, RF_Transient);
		Made->SetSuperStruct(Super);
		Made->Bind();
		Made->StaticLink(true);
		Made->ClassFlags |= CLASS_Native;
		return Made;
	}

	void Discard(UClass* Made)
	{
		Made->ClassFlags &= ~CLASS_Native;
		Made->MarkAsGarbage();
	}

	UClass* Loaded(FAutomationTestBase& Test, const TCHAR* Path)
	{
		UClass* Found = StaticLoadClass(UObject::StaticClass(), nullptr, Path, nullptr, LOAD_NoWarn | LOAD_Quiet);
		if (!Found)
		{
			Test.AddError(FString::Printf(TEXT("no class %s: its engine plugin has to be enabled in the test project"), Path));
		}
		return Found;
	}
}

IMPLEMENT_SIMPLE_AUTOMATION_TEST(FCluewrenRcRefusalTest, "Cluewren.Rc.Refusals",
	EAutomationTestFlags::EditorContext | EAutomationTestFlags::EngineFilter)

bool FCluewrenRcRefusalTest::RunTest(const FString& Parameters)
{
	using PlaytestRefusal::Refused;
	using PlaytestRefusal::RefusedValue;
	using PlaytestRefusal::DataPath;
	const auto Class = [this](const TCHAR* Path) -> UClass*
	{
		UClass* Found = FindObject<UClass>(nullptr, Path);
		if (!Found)
		{
			AddError(FString::Printf(TEXT("no class %s"), Path));
		}
		return Found;
	};
	const auto Refuses = [this](const FString& What, const UObject* Object, const TCHAR* Member, EOp Op)
	{
		TestTrue(What + TEXT(" is refused"), Object && !Refused(Object, Member ? FName(Member) : NAME_None, Op).IsEmpty());
	};
	const auto Allows = [this](const FString& What, const UObject* Object, const TCHAR* Member, EOp Op)
	{
		const FString Why = Object ? Refused(Object, Member ? FName(Member) : NAME_None, Op) : TEXT("no object");
		TestTrue(What + TEXT(" stays reachable: ") + Why, Why.IsEmpty());
	};

	// The Engine module's classes are always there; the others come from plugins a project may leave out.
	static const TSet<FName> EngineClasses = {TEXT("KismetSystemLibrary"), TEXT("GameplayStatics"), TEXT("PlayerController"),
		TEXT("PlayerInput"), TEXT("CheatManager"), TEXT("KismetRenderingLibrary"), TEXT("KismetStringTableLibrary"),
		TEXT("DataTableFunctionLibrary"), TEXT("SoundSubmix")};
	for (const TPair<FName, TSet<FName>>& Pair : PlaytestRefusal::RefusedFunctions())
	{
		UClass* Owner = FindFirstObject<UClass>(*Pair.Key.ToString(), EFindFirstObjectOptions::NativeFirst);
		if (!Owner && !EngineClasses.Contains(Pair.Key))
		{
			AddInfo(FString::Printf(TEXT("%s isn't loaded here"), *Pair.Key.ToString()));
			continue;
		}
		TestNotNull(FString::Printf(TEXT("class %s exists"), *Pair.Key.ToString()), Owner);
		for (const FName Function : Pair.Value)
		{
			TestTrue(FString::Printf(TEXT("%s.%s exists"), *Pair.Key.ToString(), *Function.ToString()),
				Owner && Owner->FindFunctionByName(Function));
		}
	}

	UClass* System = Class(TEXT("/Script/Engine.KismetSystemLibrary"));
	UClass* Statics = Class(TEXT("/Script/Engine.GameplayStatics"));
	UClass* Controller = Class(TEXT("/Script/Engine.PlayerController"));
	UClass* Cheats = Class(TEXT("/Script/Engine.CheatManager"));
	UClass* PlaySettings = Class(TEXT("/Script/UnrealEd.LevelEditorPlaySettings"));
	UObject* SystemDefaults = System ? System->GetDefaultObject() : nullptr;
	UObject* StaticsDefaults = Statics ? Statics->GetDefaultObject() : nullptr;
	if (!System || !Statics || !Controller || !Cheats || !PlaySettings)
	{
		return false;
	}

	Refuses(TEXT("C1 KismetSystemLibrary.LaunchURL"), SystemDefaults, TEXT("LaunchURL"), EOp::Call);
	Refuses(TEXT("C1 KismetSystemLibrary.QuitEditor"), SystemDefaults, TEXT("QuitEditor"), EOp::Call);
#if !UE_VERSION_OLDER_THAN(5, 9, 0)
	Refuses(TEXT("clipboard read"), SystemDefaults, TEXT("ClipboardPaste"), EOp::Call);
	Refuses(TEXT("clipboard write"), SystemDefaults, TEXT("ClipboardCopy"), EOp::Call);
#endif

	Refuses(TEXT("C2 GameplayStatics.SaveGameToSlot"), StaticsDefaults, TEXT("SaveGameToSlot"), EOp::Call);
	TestNull(TEXT("C2 GameplayStatics.SaveDataToSlot is no UFUNCTION"), Statics->FindFunctionByName(TEXT("SaveDataToSlot")));
	Refuses(TEXT("C2 BlueprintPathsLibrary"), Class(TEXT("/Script/Engine.BlueprintPathsLibrary")), TEXT("FileExists"), EOp::Call);
	if (UClass* FileSource = FindObject<UClass>(nullptr, TEXT("/Script/MediaAssets.FileMediaSource")))
	{
		Refuses(TEXT("C2 FileMediaSource.FilePath write"), NewObject<UObject>(GetTransientPackage(), FileSource), TEXT("FilePath"),
			EOp::Write);
	}
	if (UClass* Colors = Loaded(*this, TEXT("/Script/OpenColorIO.OpenColorIOConfiguration")))
	{
		Refuses(TEXT("C2 OpenColorIOConfiguration.SetConfigurationFile"), Colors->GetDefaultObject(), TEXT("SetConfigurationFile"),
			EOp::Call);
		const UFunction* Getter = Colors->FindFunctionByName(TEXT("GetConfigurationFile"));
		TestTrue(TEXT("OpenColorIOConfiguration declares GetConfigurationFile"), Getter && Getter->GetOwnerClass() == Colors);
		Allows(TEXT("OpenColorIOConfiguration.GetConfigurationFile"), Colors->GetDefaultObject(), TEXT("GetConfigurationFile"), EOp::Call);
	}
	Refuses(TEXT("C2 KismetRenderingLibrary.ExportRenderTarget"), Class(TEXT("/Script/Engine.KismetRenderingLibrary")),
		TEXT("ExportRenderTarget"), EOp::Call);
	Refuses(TEXT("C2 DataTableFunctionLibrary.FillDataTableFromCSVFile"), Class(TEXT("/Script/Engine.DataTableFunctionLibrary")),
		TEXT("FillDataTableFromCSVFile"), EOp::Call);
	if (UClass* Files = FindObject<UClass>(nullptr, TEXT("/Script/BlueprintFileUtils.BlueprintFileUtilsBPLibrary")))
	{
		Refuses(TEXT("C2 BlueprintFileUtilsBPLibrary"), Files, nullptr, EOp::Argument);
	}

	Refuses(TEXT("C3 GameplayStatics.OpenLevel"), StaticsDefaults, TEXT("OpenLevel"), EOp::Call);
	Refuses(TEXT("C3 PlayerController.ClientTravel"), Controller, TEXT("ClientTravel"), EOp::Call);

	Refuses(TEXT("C4 KismetSystemLibrary.SetIntPropertyByName"), SystemDefaults, TEXT("SetIntPropertyByName"), EOp::Call);
	Refuses(TEXT("C4 KismetSystemLibrary.SetObjectPropertyByName"), SystemDefaults, TEXT("SetObjectPropertyByName"), EOp::Call);
	Refuses(TEXT("C4 KismetSystemLibrary.K2_SetTimer"), SystemDefaults, TEXT("K2_SetTimer"), EOp::Call);
	if (UFunction* Timer = System->FindFunctionByName(TEXT("K2_SetTimerDelegate")))
	{
		FStructOnScope Scope(Timer);
		if (FDelegateProperty* Delegate = CastField<FDelegateProperty>(Timer->FindPropertyByName(TEXT("Delegate"))))
		{
			void* Value = Delegate->ContainerPtrToValuePtr<void>(Scope.GetStructMemory());
			TestTrue(TEXT("C4 an unbound delegate stays"), RefusedValue(Delegate, Value).IsEmpty());
			Delegate->GetPropertyValuePtr(Value)->BindUFunction(SystemDefaults, TEXT("PrintString"));
			TestFalse(TEXT("C4 a bound delegate is refused"), RefusedValue(Delegate, Value).IsEmpty());
		}
		else
		{
			AddError(TEXT("K2_SetTimerDelegate has no Delegate parameter"));
		}
	}
	// Any object and the name of one of its properties, whichever library declares the function and whatever it is called.
	static const TCHAR* const ByName[][2] = {
		{TEXT("/Script/Engine.KismetArrayLibrary"), TEXT("SetArrayPropertyByName")},
		{TEXT("/Script/Engine.BlueprintSetLibrary"), TEXT("SetSetPropertyByName")},
		{TEXT("/Script/Engine.BlueprintMapLibrary"), TEXT("SetMapPropertyByName")},
		{TEXT("/Script/Engine.KismetSystemLibrary"), TEXT("SetStructurePropertyByName")},
		{TEXT("/Script/Engine.KismetSystemLibrary"), TEXT("SetCollisionProfileNameProperty")},
		{TEXT("/Script/Engine.KismetSystemLibrary"), TEXT("SetEditorProperty")},
		{TEXT("/Script/Engine.KismetSystemLibrary"), TEXT("ResetEditorProperty")},
		{TEXT("/Script/Engine.KismetTextLibrary"), TEXT("EditTextPropertySourceString")},
	};
	for (const TCHAR* const* Each : ByName)
	{
		UClass* Library = Class(Each[0]);
		if (Library && TestNotNull(FString::Printf(TEXT("%s.%s exists"), *Library->GetName(), Each[1]), Library->FindFunctionByName(Each[1])))
		{
			Refuses(FString::Printf(TEXT("C4 %s.%s"), *Library->GetName(), Each[1]), Library->GetDefaultObject(), Each[1], EOp::Call);
		}
	}
	Allows(TEXT("KismetArrayLibrary.Array_Length"), Class(TEXT("/Script/Engine.KismetArrayLibrary")), TEXT("Array_Length"), EOp::Call);
	Allows(TEXT("DataTableFunctionLibrary.GetDataTableColumnAsString"), Class(TEXT("/Script/Engine.DataTableFunctionLibrary")),
		TEXT("GetDataTableColumnAsString"), EOp::Call);
	if (UClass* Python = FindObject<UClass>(nullptr, TEXT("/Script/PythonScriptPlugin.PythonScriptLibrary")))
	{
		Refuses(TEXT("C4 PythonScriptLibrary"), Python->GetDefaultObject(), TEXT("ExecutePythonCommand"), EOp::Call);
	}
	// The same shape with the property's name as a string: only the Remote Control plugin has it.
	if (UClass* Remote = FindObject<UClass>(nullptr, TEXT("/Script/RemoteControl.RemoteControlFunctionLibrary")))
	{
		for (const TCHAR* Each : {TEXT("ApplyColorWheelDelta"), TEXT("ApplyColorGradingWheelDelta")})
		{
			if (TestNotNull(FString::Printf(TEXT("RemoteControlFunctionLibrary.%s exists"), Each), Remote->FindFunctionByName(Each)))
			{
				Refuses(FString::Printf(TEXT("C4 RemoteControlFunctionLibrary.%s"), Each), Remote->GetDefaultObject(), Each, EOp::Call);
			}
		}
	}
	else
	{
		AddInfo(TEXT("RemoteControlFunctionLibrary isn't loaded here: a property's name as a string is not tried"));
	}

	TestTrue(TEXT("C5 UnrealEd is flagged editor-only"), PlaySettings->GetPackage()->HasAnyPackageFlags(PKG_EditorOnly));
	Refuses(TEXT("C5 EditorEngine"), Class(TEXT("/Script/UnrealEd.EditorEngine")), nullptr, EOp::Argument);
	for (const uint32 Flag : {uint32(PKG_EditorOnly), uint32(PKG_Developer), uint32(PKG_UncookedOnly)})
	{
		UClass* Found = nullptr;
		for (TObjectIterator<UClass> It; It && !Found; ++It)
		{
			if (It->HasAnyClassFlags(CLASS_Native) && It->GetPackage()->HasAnyPackageFlags(Flag))
			{
				Found = *It;
			}
		}
		if (TestNotNull(FString::Printf(TEXT("C5 a class in a package flagged 0x%x"), Flag), Found))
		{
			Refuses(FString::Printf(TEXT("C5 %s (%s)"), *Found->GetName(), *Found->GetPackage()->GetName()), Found->GetDefaultObject(),
				nullptr, EOp::Read);
		}
	}

	Refuses(TEXT("C6 KismetSystemLibrary.GetCommandLine"), SystemDefaults, TEXT("GetCommandLine"), EOp::Call);
	Refuses(TEXT("C6 KismetSystemLibrary.GetDeviceId"), SystemDefaults, TEXT("GetDeviceId"), EOp::Call);

	Refuses(TEXT("C7 KismetSystemLibrary.ExecuteConsoleCommand"), SystemDefaults, TEXT("ExecuteConsoleCommand"), EOp::Call);
	TestNull(TEXT("C7 PlayerController.ConsoleCommand is no UFUNCTION"), Controller->FindFunctionByName(TEXT("ConsoleCommand")));
	Refuses(TEXT("C7 PlayerController.SendToConsole"), Controller->GetDefaultObject(), TEXT("SendToConsole"), EOp::Call);
	Refuses(TEXT("C7 PlayerInput.SetBind"), Class(TEXT("/Script/Engine.PlayerInput")), TEXT("SetBind"), EOp::Call);
	Refuses(TEXT("C7 CheatManager.CheatScript"), Cheats->GetDefaultObject(), TEXT("CheatScript"), EOp::Call);
	Refuses(TEXT("C7 PlayerController.ServerExec"), Controller, TEXT("ServerExec"), EOp::Call);
	Refuses(TEXT("C7 PlayerController.ServerExecRPC"), Controller, TEXT("ServerExecRPC"), EOp::Call);
	Refuses(TEXT("C7 PlayerController.ConsoleKey"), Controller, TEXT("ConsoleKey"), EOp::Call);
	Refuses(TEXT("C7 PlayerController.RestartLevel"), Controller, TEXT("RestartLevel"), EOp::Call);
	Refuses(TEXT("C7 CheatManager.God, a console command Blueprints can call too"), Cheats, TEXT("God"), EOp::Call);
	Refuses(TEXT("C2 CheatManager.BugIt"), Cheats, TEXT("BugIt"), EOp::Call);
	Refuses(TEXT("C3 PlayerController.ClientSetHUD, an RPC Blueprints can call too"), Controller, TEXT("ClientSetHUD"), EOp::Call);

	// The rule those follow, over every function loaded here (this project has no code of its own with functions): rc
	// calls an engine function only when Blueprints can, and no console command and no RPC.
	int32 Closed = 0;
	TArray<FString> Open;
	for (TObjectIterator<UFunction> It; It; ++It)
	{
		const UClass* Owner = It->GetOwnerClass();
		if (!Owner || !Owner->HasAnyClassFlags(CLASS_Native) || It->HasAnyFunctionFlags(FUNC_Delegate)
			|| (It->HasAnyFunctionFlags(FUNC_BlueprintCallable | FUNC_BlueprintPure) && !It->HasAnyFunctionFlags(FUNC_Exec | FUNC_Net)))
		{
			continue;
		}
		++Closed;
		if (Refused(Owner, It->GetFName(), EOp::Call).IsEmpty())
		{
			Open.Add(Owner->GetName() + TEXT(".") + It->GetName());
		}
	}
	// A Blueprint's function is judged as the Blueprint declares it, not as the engine declares what it overrides.
	UClass* Sky = LoadObject<UClass>(nullptr, TEXT("/Engine/EngineSky/BP_Sky_Sphere.BP_Sky_Sphere_C"));
	UFunction* Script = Sky ? Sky->FindFunctionByName(TEXT("UserConstructionScript")) : nullptr;
	if (TestTrue(TEXT("BP_Sky_Sphere has a construction script of its own"), Script && Script->GetOwnerClass() == Sky))
	{
		Allows(TEXT("a Blueprint's own UserConstructionScript"), Sky, TEXT("UserConstructionScript"), EOp::Call);
		Refuses(TEXT("C4 Actor.UserConstructionScript"), Class(TEXT("/Script/Engine.Actor")), TEXT("UserConstructionScript"), EOp::Call);
		// Compiling a Blueprint keeps its class object and makes its functions anew: an answer given for a name is good
		// for the function the name stood for then. Here the Blueprint loses its function, as a compile without it would.
		Sky->RemoveFunctionFromFunctionMap(Script);
		Sky->ClearFunctionMapsCaches();
		Refuses(TEXT("C4 the engine's UserConstructionScript, once the Blueprint has none"), Sky, TEXT("UserConstructionScript"), EOp::Call);
		Sky->AddFunctionToFunctionMap(Script, Script->GetFName());
		Sky->ClearFunctionMapsCaches();
		Allows(TEXT("the Blueprint's own UserConstructionScript, once it has one again"), Sky, TEXT("UserConstructionScript"), EOp::Call);
	}
	Open.Sort();
	AddInfo(FString::Printf(TEXT("%d engine functions are console commands, RPCs or out of Blueprints' reach"), Closed));
	TestTrue(TEXT("C7 there are such functions"), Closed > 0);
	if (Open.Num() > 0)
	{
		const int32 Shown = FMath::Min(Open.Num(), 20);
		AddError(FString::Printf(TEXT("%d of them stay reachable, such as %s"), Open.Num(),
			*FString::Join(TArrayView<const FString>(Open.GetData(), Shown), TEXT(", "))));
	}

	UObject* Play = PlaySettings->GetDefaultObject();
	Refuses(TEXT("C8 LevelEditorPlaySettings read"), Play, TEXT("PlayNetMode"), EOp::Read);
	Refuses(TEXT("C8 LevelEditorPlaySettings write"), Play, TEXT("PlayNetMode"), EOp::Write);
	Refuses(TEXT("C8 LevelEditorPlaySettings as an argument"), Play, nullptr, EOp::Argument);
	if (UFunction* Display = System->FindFunctionByName(TEXT("GetDisplayName")))
	{
		FStructOnScope Scope(Display);
		if (FObjectPropertyBase* Param = CastField<FObjectPropertyBase>(Display->FindPropertyByName(TEXT("Object"))))
		{
			void* Value = Param->ContainerPtrToValuePtr<void>(Scope.GetStructMemory());
			Param->SetObjectPropertyValue(Value, Play);
			TestFalse(TEXT("C8 LevelEditorPlaySettings as a converted value"), RefusedValue(Param, Value).IsEmpty());
			Param->SetObjectPropertyValue(Value, StaticsDefaults);
			TestTrue(TEXT("C8 another object as a converted value stays"), RefusedValue(Param, Value).IsEmpty());
		}
	}
	if (UClass* General = Class(TEXT("/Script/EngineSettings.GeneralProjectSettings")))
	{
		Refuses(TEXT("C8 GeneralProjectSettings write"), General->GetDefaultObject(), TEXT("ProjectName"), EOp::Write);
		Allows(TEXT("C8 GeneralProjectSettings read"), General->GetDefaultObject(), TEXT("ProjectName"), EOp::Read);
	}

	// A config class's default object is its settings, and a function called on it that is no getter changes them. A
	// static function only has its class there.
	if (UClass* Input = Class(TEXT("/Script/Engine.InputSettings")))
	{
		UObject* Defaults = Input->GetDefaultObject();
		Refuses(TEXT("C8 InputSettings.SaveKeyMappings"), Defaults, TEXT("SaveKeyMappings"), EOp::Call);
		Refuses(TEXT("C8 InputSettings.AddActionMapping"), Defaults, TEXT("AddActionMapping"), EOp::Call);
		Refuses(TEXT("C8 InputSettings.RemoveActionMapping"), Defaults, TEXT("RemoveActionMapping"), EOp::Call);
		Allows(TEXT("C8 InputSettings.GetInputSettings, static"), Defaults, TEXT("GetInputSettings"), EOp::Call);
		Allows(TEXT("C8 InputSettings.GetActionNames, const"), Defaults, TEXT("GetActionNames"), EOp::Call);
	}
	Refuses(TEXT("C8 a member function on an actor class's defaults"), Controller->GetDefaultObject(), TEXT("SetControlRotation"), EOp::Call);
	if (UClass* Navigation = FindObject<UClass>(nullptr, TEXT("/Script/NavigationSystem.NavigationSystemV1")))
	{
		TestTrue(TEXT("NavigationSystemV1 is a config class"), Navigation->HasAnyClassFlags(CLASS_Config));
		Allows(TEXT("C8 a static function of a config class"), Navigation->GetDefaultObject(), TEXT("K2_GetRandomReachablePointInRadius"),
			EOp::Call);
	}
	else
	{
		AddInfo(TEXT("NavigationSystemV1 isn't loaded here"));
	}
	// The settings objects that are no class defaults and save themselves.
	for (const TCHAR* Path : {TEXT("/Script/Engine.GameUserSettings"), TEXT("/Script/EnhancedInput.EnhancedInputUserSettings")})
	{
		UClass* Settings = FindObject<UClass>(nullptr, Path);
		if (!Settings)
		{
			AddInfo(FString::Printf(TEXT("%s isn't loaded here"), Path));
			continue;
		}
		UObject* Instance = NewObject<UObject>(GetTransientPackage(), Settings);
		Refuses(FString::Printf(TEXT("C8 %s.ApplySettings"), *Settings->GetName()), Instance, TEXT("ApplySettings"), EOp::Call);
		Refuses(FString::Printf(TEXT("C8 %s.SaveSettings"), *Settings->GetName()), Instance, TEXT("SaveSettings"), EOp::Call);
	}
	if (UClass* UserSettings = Class(TEXT("/Script/Engine.GameUserSettings")))
	{
		UObject* Instance = NewObject<UObject>(GetTransientPackage(), UserSettings);
		Refuses(TEXT("C8 GameUserSettings write"), Instance, TEXT("ResolutionSizeX"), EOp::Write);
		Allows(TEXT("C8 GameUserSettings read"), Instance, TEXT("ResolutionSizeX"), EOp::Read);
		Allows(TEXT("C8 GameUserSettings.GetScreenResolution"), Instance, TEXT("GetScreenResolution"), EOp::Call);
		Allows(TEXT("C8 GameUserSettings.GetGameUserSettings, static"), UserSettings->GetDefaultObject(), TEXT("GetGameUserSettings"),
			EOp::Call);
		// A getter's name that comes to stand for a function that changes the settings, as it does when a Blueprint
		// settings class is compiled with the function no longer pure.
		UFunction* Getter = UserSettings->FindFunctionByName(TEXT("GetScreenResolution"));
		UFunction* Setter = UserSettings->FindFunctionByName(TEXT("ApplySettings"));
		if (TestTrue(TEXT("GameUserSettings has GetScreenResolution and ApplySettings"), Getter && Setter))
		{
			UserSettings->AddFunctionToFunctionMap(Setter, Getter->GetFName());
			UserSettings->ClearFunctionMapsCaches();
			Refuses(TEXT("C8 a getter's name, once it stands for a function that changes the settings"), Instance,
				TEXT("GetScreenResolution"), EOp::Call);
			UserSettings->AddFunctionToFunctionMap(Getter, Getter->GetFName());
			UserSettings->ClearFunctionMapsCaches();
			Allows(TEXT("C8 GameUserSettings.GetScreenResolution, once it is the getter again"), Instance, TEXT("GetScreenResolution"),
				EOp::Call);
		}
	}
	// What a settings object owns is its settings too: the key profile holds the user's key bindings.
	UClass* InputUserSettings = FindObject<UClass>(nullptr, TEXT("/Script/EnhancedInput.EnhancedInputUserSettings"));
	UClass* KeyProfile = FindObject<UClass>(nullptr, TEXT("/Script/EnhancedInput.EnhancedPlayerMappableKeyProfile"));
	if (InputUserSettings && KeyProfile)
	{
		UObject* Owned = NewObject<UObject>(NewObject<UObject>(GetTransientPackage(), InputUserSettings), KeyProfile);
		TestNotNull(TEXT("EnhancedPlayerMappableKeyProfile.ResetToDefault exists"), KeyProfile->FindFunctionByName(TEXT("ResetToDefault")));
		Refuses(TEXT("C8 a key profile's ResetToDefault"), Owned, TEXT("ResetToDefault"), EOp::Call);
		Refuses(TEXT("C8 a key profile's SetDisplayName"), Owned, TEXT("SetDisplayName"), EOp::Call);
		Refuses(TEXT("C8 a key profile write"), Owned, TEXT("DisplayName"), EOp::Write);
		Allows(TEXT("C8 a key profile read"), Owned, TEXT("DisplayName"), EOp::Read);
		Allows(TEXT("C8 a key profile's GetProfileDisplayName, const"), Owned, TEXT("GetProfileDisplayName"), EOp::Call);
		Allows(TEXT("a key profile no settings object owns"), NewObject<UObject>(GetTransientPackage(), KeyProfile), TEXT("ResetToDefault"),
			EOp::Call);
	}
	else
	{
		AddInfo(TEXT("Enhanced Input's user settings aren't loaded here"));
	}

	const FString Data = FPaths::ProjectDir() / TEXT(".cluewren/runs/x/evil.umap");
	for (const FString& Path : {Data, FPaths::ConvertRelativePathToFull(Data), FString(TEXT(".cluewren")),
		FString(TEXT(".cluewren/export/summary.txt")), FString(TEXT(".CLUEWREN\\memory\\lib.cs")), FString(TEXT("Content/../.cluewren/x")),
		FString(TEXT("/Game/../.cluewren/x"))})
	{
		TestTrue(TEXT("C9 data path ") + Path, DataPath(Path));
	}
	for (const TCHAR* Path : {TEXT("/Game/Maps/Level"), TEXT("/Script/Engine.Default__GameplayStatics"), TEXT("Saved/Logs/x.log"),
		TEXT("Saved/Cluewren/x.uasset"), TEXT("/Temp/Cluewren/runs/x/evil"), TEXT(".cluewrenx/y"),
		TEXT("/Game/Maps/Level.Level:PersistentLevel.BP_Door_C_3")})
	{
		TestFalse(FString(TEXT("C9 not data ")) + Path, DataPath(Path));
	}
	TestNull(TEXT("C9 ResolveObject refuses .cluewren"), PlaytestJson::ResolveObject(Data));
	TSharedPtr<FJsonValue> Deep = MakeShared<FJsonValueString>(TEXT(".cluewren/x.uasset"));
	TSharedPtr<FJsonValue> Flat = MakeShared<FJsonValueNumber>(1);
	for (int32 i = 0; i < 20; ++i)
	{
		Deep = MakeShared<FJsonValueArray>(TArray<TSharedPtr<FJsonValue>>{Deep});
		Flat = MakeShared<FJsonValueArray>(TArray<TSharedPtr<FJsonValue>>{Flat});
	}
	TestFalse(TEXT("C9 a path nested past the depth checked"), PlaytestRefusal::RefusedJson(Deep).IsEmpty());
	TestFalse(TEXT("C9 a value nested past the depth checked"), PlaytestRefusal::RefusedJson(Flat).IsEmpty());
	TestTrue(TEXT("C9 a shallow value stays"), PlaytestRefusal::RefusedJson(MakeShared<FJsonValueArray>(
		TArray<TSharedPtr<FJsonValue>>{MakeShared<FJsonValueNumber>(1)})).IsEmpty());
	if (UFunction* Print = System->FindFunctionByName(TEXT("PrintString")))
	{
		FStructOnScope Scope(Print);
		if (FStrProperty* Text = CastField<FStrProperty>(Print->FindPropertyByName(TEXT("InString"))))
		{
			void* Value = Text->ContainerPtrToValuePtr<void>(Scope.GetStructMemory());
			Text->SetPropertyValue(Value, TEXT(".cluewren/runs/x/evil.umap"));
			TestFalse(TEXT("C9 a string into .cluewren"), RefusedValue(Text, Value).IsEmpty());
			Text->SetPropertyValue(Value, TEXT("hello/world"));
			TestTrue(TEXT("C9 another string stays"), RefusedValue(Text, Value).IsEmpty());
		}
	}

	for (const FString& Prefix : PlaytestRefusal::RefusedPackages())
	{
		for (TObjectIterator<UClass> It; It; ++It)
		{
			if (It->HasAnyClassFlags(CLASS_Native) && It->GetPackage()->GetName().StartsWith(Prefix))
			{
				Refuses(FString::Printf(TEXT("a class under %s (%s)"), *Prefix, *It->GetName()), *It, nullptr, EOp::Argument);
				break;
			}
		}
	}

	Allows(TEXT("GameplayStatics.GetPlayerCharacter"), StaticsDefaults, TEXT("GetPlayerCharacter"), EOp::Call);
	Allows(TEXT("KismetSystemLibrary.PrintString"), SystemDefaults, TEXT("PrintString"), EOp::Call);
	Allows(TEXT("PlayerController.SetPause"), Controller->GetDefaultObject(), TEXT("SetPause"), EOp::Call);
	Allows(TEXT("Actor.K2_TeleportTo"), Class(TEXT("/Script/Engine.Actor")), TEXT("K2_TeleportTo"), EOp::Call);
	Allows(TEXT("Controller.SetControlRotation"), Controller, TEXT("SetControlRotation"), EOp::Call);
	Allows(TEXT("the Actor class as an argument"), Class(TEXT("/Script/Engine.Actor")), nullptr, EOp::Argument);
	Allows(TEXT("an instance's property write"), NewObject<UObject>(GetTransientPackage(), Class(TEXT("/Script/Engine.StaticMesh"))),
		TEXT("LightMapResolution"), EOp::Write);
	return true;
}

IMPLEMENT_SIMPLE_AUTOMATION_TEST(FCluewrenRcDataFolderTest, "Cluewren.Rc.DataFolder",
	EAutomationTestFlags::EditorContext | EAutomationTestFlags::EngineFilter)

bool FCluewrenRcDataFolderTest::RunTest(const FString& Parameters)
{
	using PlaytestRefusal::DataPath;
	for (const TCHAR* Path : {TEXT(".cluewren/x"), TEXT("a/.CLUEWREN/x"), TEXT("C:\\other\\.cluewren\\x"),
		TEXT("\\\\server\\share\\.cluewren\\x"), TEXT(".cluewren."), TEXT(".cluewren "), TEXT(".cluewren::$INDEX_ALLOCATION"),
		TEXT(".cluewren:x"), TEXT("file:///C:/p/%2Ecluewren/x"), TEXT("Q:/nowhere/.cluewren./memory/lib.cs"), TEXT("C:.cluewren\\x"),
		TEXT("c:.CLUEWREN"), TEXT(".cluewren"), TEXT("%2Ecluewren%2Fmemory%2Flib.cs"), TEXT("CLUEWR~1"), TEXT("C:/p/cl12ab~1/x"),
		TEXT("CLUEW~12/x"), TEXT("CLUEWR~1./x"), TEXT("cluewr~3:x")})
	{
		TestTrue(FString(TEXT("C9 data folder: ")) + Path, DataPath(Path));
	}
	for (const TCHAR* Path : {TEXT(".cluewrens/x"), TEXT("x.cluewren/y"), TEXT("my.cluewren"), TEXT("a/cluewren/b"),
		TEXT("C:/PROGRA~1/Game/Content/x.uasset"), TEXT("Assets/NUL"), TEXT("file:///C:/p/%2Ecluewrens/x"), TEXT("C:.cluewrens\\x"),
		TEXT("PROGRA~1"), TEXT("CLUEWRE~1/x"), TEXT("CLUEWREN~1/x"), TEXT("CLUEWR~1.txt"), TEXT("CLUEWR~/x"), TEXT("CLUEWR~1a")})
	{
		TestFalse(FString(TEXT("C9 not the data folder: ")) + Path, DataPath(Path));
	}
	TestFalse(TEXT("C9 the folder alone as an rc value"), PlaytestRefusal::RefusedJson(MakeShared<FJsonValueString>(TEXT(".cluewren"))).IsEmpty());
	TestFalse(TEXT("C9 the folder percent-encoded as an rc value"),
		PlaytestRefusal::RefusedJson(MakeShared<FJsonValueString>(TEXT("%2Ecluewren%2Fmemory%2Flib.cs"))).IsEmpty());
	TestTrue(TEXT("C9 another word as an rc value"), PlaytestRefusal::RefusedJson(MakeShared<FJsonValueString>(TEXT("cluewren"))).IsEmpty());

	IFileManager& Files = IFileManager::Get();
	FString Root = FPaths::ConvertRelativePathToFull(FPaths::ProjectDir());
	FPaths::NormalizeDirectoryName(Root);
	const FString Data = Root / TEXT(".cluewren");
	const bool bMade = !Files.DirectoryExists(*Data);
	Files.MakeDirectory(*Data, true);
	FString Folder = Data;
	FPaths::MakePlatformFilename(Folder);
	TCHAR Short[4096];
	const DWORD Length = GetShortPathNameW(*Folder, Short, (DWORD)UE_ARRAY_COUNT(Short));
	const FString Name = Length > 0 && Length < UE_ARRAY_COUNT(Short) ? FPaths::GetCleanFilename(FString((int32)Length, Short)) : FString();
	if (!Name.IsEmpty() && !Name.Equals(TEXT(".cluewren"), ESearchCase::IgnoreCase))
	{
		AddInfo(FString::Printf(TEXT("the folder's short name here: %s"), *Name));
		TestTrue(TEXT("C9 the folder's short name"), DataPath(Name / TEXT("memory/lib.cs")));
		TestTrue(TEXT("C9 the folder's short name, under any root"), DataPath(FString(TEXT("D:/elsewhere/")) + Name.ToLower() + TEXT("/x")));
	}
	else
	{
		AddInfo(FString::Printf(TEXT("%s has no 8.3 short name: that case is not tried"), *Data));
	}
	if (bMade)
	{
		Files.DeleteDirectory(*Data);
	}
	return true;
}

IMPLEMENT_SIMPLE_AUTOMATION_TEST(FCluewrenRcSessionMapTest, "Cluewren.Rc.SessionMap",
	EAutomationTestFlags::EditorContext | EAutomationTestFlags::EngineFilter)

bool FCluewrenRcSessionMapTest::RunTest(const FString& Parameters)
{
	for (const TCHAR* Map : {TEXT("C:/Maps/Arena"), TEXT("C:Arena"), TEXT("C:\\Maps\\Arena.umap"), TEXT("\\\\server\\share\\Arena"),
		TEXT("//server/share/Arena"), TEXT("\\\\.\\COM1"), TEXT("\\\\?\\C:\\Maps\\Arena"), TEXT("/C:/Maps/Arena"), TEXT("file:///C:/Maps/Arena"),
		TEXT("127.0.0.1:7777"), TEXT("Arena?listen"), TEXT("/Game/Maps/Arena?listen"), TEXT("Arena#Portal"), TEXT("example.com"),
		TEXT("10.0.0.1"), TEXT("[arena-server]"), TEXT("[::1]"), TEXT("\\Windows\\outside.umap"), TEXT("Arena;x"), TEXT("Arena Lobby"),
		TEXT("Arena%20Lobby"), TEXT("Arena.Arena"), TEXT("Arena|x"), TEXT("/Game/Maps/"), TEXT("/Game//Maps/Arena"), TEXT("/Game/.Maps"),
		TEXT("/Game/Maps/Arena.Arena.Arena"), TEXT("/Game/Ma.ps/Arena"), TEXT("Arena.demo"), TEXT("Arena.sav"), TEXT("Arena'"),
		TEXT("Arena\"x"), TEXT("Arena\tx"), TEXT("/"), TEXT("")})
	{
		TestFalse(FString(TEXT("not a level's name: ")) + Map, PlaytestLevels::Shaped(Map));
		FString Package, Error;
		TestFalse(FString(TEXT("no level: ")) + Map, PlaytestLevels::Resolve(Map, Package, Error));
		TestTrue(FString(TEXT("no level, in so many words: ")) + Map, Error.StartsWith(TEXT("No level named ")));
		TestTrue(FString(TEXT("nothing to open: ")) + Map, Package.IsEmpty());
	}
	for (const TCHAR* Map : {TEXT("/Game/Maps/Arena"), TEXT("/Game/Maps/Arena.Arena"), TEXT("/Game/Maps/Arena.umap"), TEXT("Arena"),
		TEXT("Arena.umap"), TEXT("ARENA.UMAP"), TEXT(" Lobby "), TEXT("Arena_2-b"), TEXT("Maps/Arena")})
	{
		TestTrue(FString(TEXT("a level's name: ")) + Map, PlaytestLevels::Shaped(Map));
	}
	// Shaped, but no level of the project's: matched against the project's levels, never looked for elsewhere.
	for (const TCHAR* Map : {TEXT("/Windows/outside"), TEXT("/Engine/Maps/Entry"), TEXT("localhost"), TEXT("Maps/Arena")})
	{
		FString Package, Error;
		TestFalse(FString(TEXT("no such level: ")) + Map, PlaytestLevels::Resolve(Map, Package, Error));
		TestTrue(FString(TEXT("nothing to open: ")) + Map, Package.IsEmpty());
	}
	const TArray<FString> Levels = PlaytestLevels::List();
	if (Levels.Num() > 0)
	{
		FString Package, Error;
		TestTrue(TEXT("a level of the project's"), PlaytestLevels::Resolve(Levels[0].ToLower(), Package, Error));
		TestEqual(TEXT("what is opened is the project's own name for it"), Package, Levels[0]);
	}
	else
	{
		AddInfo(TEXT("the project has no level: resolving one is not tried"));
	}
	return true;
}

IMPLEMENT_SIMPLE_AUTOMATION_TEST(FCluewrenRcCensusTest, "Cluewren.Rc.Census",
	EAutomationTestFlags::EditorContext | EAutomationTestFlags::EngineFilter)

bool FCluewrenRcCensusTest::RunTest(const FString& Parameters)
{
	using PlaytestRefusal::Refused;
	static const TMap<FString, FString> Reviewed = {
		{TEXT("KismetSystemLibrary.CanLaunchURL"), TEXT("answers whether, launches nothing")},
		{TEXT("KismetSystemLibrary.ConvertToAbsolutePath"), TEXT("a string")},
		{TEXT("KismetSystemLibrary.ConvertToRelativePath"), TEXT("a string")},
		{TEXT("KismetSystemLibrary.NormalizeFilename"), TEXT("a string")},
		{TEXT("KismetSystemLibrary.ParseCommandLine"), TEXT("parses the string it is given")},
		{TEXT("KismetSystemLibrary.BreakSoftClassPath"), TEXT("a struct")},
		{TEXT("KismetSystemLibrary.BreakSoftObjectPath"), TEXT("a struct")},
		{TEXT("KismetSystemLibrary.BreakTopLevelAssetPath"), TEXT("a struct")},
		{TEXT("KismetSystemLibrary.MakeSoftClassPath"), TEXT("a struct")},
		{TEXT("KismetSystemLibrary.MakeSoftObjectPath"), TEXT("a struct")},
		{TEXT("MediaPlayer.CanPlayUrl"), TEXT("answers whether, opens nothing")},
		{TEXT("MediaPlateComponent.OnMediaOpened"), TEXT("an event the player raises")},
		{TEXT("Actor.SetFolderPath"), TEXT("the outliner's folder")},
		{TEXT("AssetImportData.ScriptedAddFilename"), TEXT("import metadata")},
		{TEXT("KismetStringLibrary.Conv_InputDeviceIdToString"), TEXT("an input device's id, not the host's")},
		{TEXT("InputDeviceSubsystem.GetMostRecentlyUsedInputDeviceId"), TEXT("an input device's id, not the host's")},
		{TEXT("PCGBlueprintHelpers.ExtractStructureAsAttributeSet"), TEXT("a property path")},
	};
	static const TMap<FString, FString> ReviewedClasses = {
		{TEXT("AssetRegistry"), TEXT("package paths in the asset registry")},
		{TEXT("InputDeviceLibrary"), TEXT("input device ids")},
		{TEXT("PluginBlueprintLibrary"), TEXT("a plugin's folders, read")},
		{TEXT("ModularRig"), TEXT("rig element paths")},
		{TEXT("ModularRigController"), TEXT("rig element paths")},
		{TEXT("RigHierarchyController"), TEXT("rig element paths")},
		{TEXT("MovieSceneSequenceExtensions"), TEXT("sequence folder and binding paths")},
		{TEXT("MovieScenePropertyTrackExtensions"), TEXT("property paths")},
		{TEXT("MovieSceneFolderExtensions"), TEXT("sequence folders")},
	};
	static const TArray<FString> NamedLike = {TEXT("CommandLine"), TEXT("Clipboard"), TEXT("EnvironmentVariable"), TEXT("DeviceId"),
		TEXT("ConsoleCommand"), TEXT("Python"), TEXT("LaunchURL")};
	TArray<FString> Unreviewed;
	int32 Seen = 0;
	for (TObjectIterator<UFunction> It; It; ++It)
	{
		UFunction* Function = *It;
		UClass* Owner = Function->GetOuterUClass();
		if (!Owner || Function->HasAnyFunctionFlags(FUNC_Delegate) || !Function->HasAnyFunctionFlags(FUNC_Native)
			|| !Refused(Owner, NAME_None, EOp::Argument).IsEmpty())
		{
			continue;
		}
		const FString Name = Function->GetName();
		bool bHit = NamedLike.ContainsByPredicate([&Name](const FString& Like) { return Name.Contains(Like); });
		for (TFieldIterator<FProperty> P(Function); P && P->HasAnyPropertyFlags(CPF_Parm) && !bHit; ++P)
		{
			bHit = StringLike(*P) && !P->HasAnyPropertyFlags(CPF_ReturnParm) && PathLike(P->GetName());
		}
		if (!bHit)
		{
			continue;
		}
		++Seen;
		const FString Key = Owner->GetName() + TEXT(".") + Name;
		if (Refused(Owner, Function->GetFName(), EOp::Call).IsEmpty() && !Reviewed.Contains(Key)
			&& !ReviewedClasses.Contains(Owner->GetName()))
		{
			Unreviewed.Add(Key + TEXT(" (") + Owner->GetPackage()->GetName() + TEXT(")"));
		}
	}
	// A function that takes any object and names a property or a function of it reaches that member by name.
	static const TMap<FString, FString> ReviewedByName = {
		{TEXT("KismetSystemLibrary.K2_ClearTimer"), TEXT("names a timer that was set, calls nothing")},
		{TEXT("KismetSystemLibrary.K2_PauseTimer"), TEXT("names a timer that was set, calls nothing")},
		{TEXT("KismetSystemLibrary.K2_UnPauseTimer"), TEXT("names a timer that was set, calls nothing")},
		{TEXT("KismetSystemLibrary.K2_IsTimerActive"), TEXT("answers about a timer that was set")},
		{TEXT("KismetSystemLibrary.K2_IsTimerPaused"), TEXT("answers about a timer that was set")},
		{TEXT("KismetSystemLibrary.K2_TimerExists"), TEXT("answers about a timer that was set")},
		{TEXT("KismetSystemLibrary.K2_GetTimerElapsedTime"), TEXT("answers about a timer that was set")},
		{TEXT("KismetSystemLibrary.K2_GetTimerRemainingTime"), TEXT("answers about a timer that was set")},
	};
	int32 ByName = 0;
	for (TObjectIterator<UFunction> It; It; ++It)
	{
		UFunction* Function = *It;
		UClass* Owner = Function->GetOuterUClass();
		if (!Owner || Function->HasAnyFunctionFlags(FUNC_Delegate) || !Function->HasAnyFunctionFlags(FUNC_Native)
			|| !Refused(Owner, NAME_None, EOp::Argument).IsEmpty())
		{
			continue;
		}
		bool bObject = false;
		bool bMember = false;
		for (TFieldIterator<FProperty> P(Function); P && P->HasAnyPropertyFlags(CPF_Parm); ++P)
		{
			const FObjectPropertyBase* Object = CastField<FObjectPropertyBase>(*P);
			bObject |= Object && Object->PropertyClass == UObject::StaticClass() && !P->HasAnyPropertyFlags(CPF_ReturnParm);
			bMember |= StringLike(*P) && (P->GetName().Contains(TEXT("PropertyName")) || P->GetName().Contains(TEXT("FunctionName")));
		}
		if (!bObject || !bMember)
		{
			continue;
		}
		++ByName;
		const FString Key = Owner->GetName() + TEXT(".") + Function->GetName();
		if (Refused(Owner, Function->GetFName(), EOp::Call).IsEmpty() && !ReviewedByName.Contains(Key))
		{
			Unreviewed.Add(TEXT("by name: ") + Key + TEXT(" (") + Owner->GetPackage()->GetName() + TEXT(")"));
		}
	}
	AddInfo(FString::Printf(TEXT("%d native functions take any object and the name of a member of it"), ByName));
	// Writable string properties too: rc writes any property, and one can hold what a refused function would take.
	static const TMap<FString, FString> ReviewedProperties = {
		{TEXT("Actor.FolderPath"), TEXT("the outliner's folder")},
		{TEXT("ActorFolder.FolderLabel"), TEXT("the outliner's folder")},
		{TEXT("LevelStreaming.FolderPath"), TEXT("the outliner's folder")},
		{TEXT("MovieSceneFolder.FolderName"), TEXT("a sequence folder")},
		{TEXT("MovieScenePropertyTrack.PropertyPath"), TEXT("a property path")},
		{TEXT("NiagaraDataInterfacePropertyInterface.InterfacePath"), TEXT("a property path")},
		{TEXT("PCGGenericUserParameterGetSettings.PropertyPath"), TEXT("a property path")},
		{TEXT("PCGPointFromMeshSettings.MeshPathAttributeName"), TEXT("an attribute name")},
		{TEXT("PCGGetAssetListSettings.Directory"), TEXT("a package path in the project")},
		{TEXT("PCGDataTableRowToParamDataSettings.PathOverride"), TEXT("a package path in the project")},
		{TEXT("WorldPartitionHLOD.HLODResourcesPackagePath"), TEXT("a package path in the project")},
		{TEXT("PlayerState.SavedNetworkAddress"), TEXT("the game's own state")},
		{TEXT("PlatformInterfaceWebResponse.OriginalURL"), TEXT("a response's data")},
		{TEXT("VerseClass.MangledPackageVersePath"), TEXT("Verse metadata")},
		{TEXT("VerseClass.PackageRelativeVersePath"), TEXT("Verse metadata")},
	};
	// Import metadata (reimporting is the editor's) and the Niagara baker's asset path formats.
	static const TArray<FString> ReviewedNames = {TEXT("SourceFilePath"), TEXT("SourceFileTimestamp"), TEXT("ImportPath"),
		TEXT("SourceFilename")};
	static const TArray<FString> ReviewedPrefixes = {TEXT("Datasmith"), TEXT("NiagaraBakerOutput")};
	int32 Properties = 0;
	for (TObjectIterator<UClass> It; It; ++It)
	{
		UClass* Owner = *It;
		if (!Owner->HasAnyClassFlags(CLASS_Native) || !Refused(Owner, NAME_None, EOp::Argument).IsEmpty())
		{
			continue;
		}
		for (TFieldIterator<FProperty> P(Owner, EFieldIteratorFlags::ExcludeSuper); P; ++P)
		{
			const FStructProperty* Struct = CastField<FStructProperty>(*P);
			const bool bPathStruct = Struct && (Struct->Struct->GetFName() == TEXT("FilePath") || Struct->Struct->GetFName() == TEXT("DirectoryPath"));
			if ((!StringLike(*P) && !bPathStruct) || !PathLike(P->GetName()))
			{
				continue;
			}
			++Properties;
			const FString Key = Owner->GetName() + TEXT(".") + P->GetName();
			// A config value lives on the class's defaults, which rc doesn't write (C8).
			const bool bConfig = Owner->HasAnyClassFlags(CLASS_Config) && P->HasAnyPropertyFlags(CPF_Config | CPF_GlobalConfig);
			const FString OwnerName = Owner->GetName();
			if (Refused(Owner, P->GetFName(), EOp::Write).IsEmpty() && !bConfig && !ReviewedProperties.Contains(Key)
				&& !ReviewedClasses.Contains(OwnerName) && !ReviewedNames.Contains(P->GetName())
				&& !ReviewedPrefixes.ContainsByPredicate([&OwnerName](const FString& Prefix) { return OwnerName.StartsWith(Prefix); }))
			{
				Unreviewed.Add(TEXT("property ") + Key + TEXT(" (") + Owner->GetPackage()->GetName() + TEXT(")"));
			}
		}
	}
	Unreviewed.Sort();
	AddInfo(FString::Printf(TEXT("%d path-, URL- or command-taking native functions and %d such properties outside refused classes"),
		Seen, Properties));
	for (const FString& Key : Unreviewed)
	{
		AddError(TEXT("neither refused nor reviewed: ") + Key);
	}
	return true;
}

IMPLEMENT_SIMPLE_AUTOMATION_TEST(FCluewrenRcLongNamesTest, "Cluewren.Rc.LongNames",
	EAutomationTestFlags::EditorContext | EAutomationTestFlags::EngineFilter)

// The engine stops with a check on a name of 1024 characters or more: none is made from what harness code sends.
bool FCluewrenRcLongNamesTest::RunTest(const FString& Parameters)
{
	const FString Long = FString::ChrN(1100, TEXT('a'));
	const FString Half = FString::ChrN(600, TEXT('a'));
	TestNull(TEXT("an object's name"), PlaytestJson::ResolveObject(Long));
	TestNull(TEXT("a package's name"), PlaytestJson::ResolveObject(TEXT("/Game/") + Long));
	TestNull(TEXT("a package's name of short parts"), PlaytestJson::ResolveObject(TEXT("/Game/") + Half + TEXT("/") + Half));
	TestNull(TEXT("an object's name in a package"), PlaytestJson::ResolveObject(TEXT("/Script/Engine.") + Long));
	TestNull(TEXT("a subobject's name"), PlaytestJson::ResolveObject(TEXT("/Script/Engine.Default__KismetSystemLibrary:") + Long));
	TestNotNull(TEXT("an object"), PlaytestJson::ResolveObject(TEXT("/Script/Engine.Default__KismetSystemLibrary")));

	UClass* System = FindObject<UClass>(nullptr, TEXT("/Script/Engine.KismetSystemLibrary"));
	if (!TestNotNull(TEXT("KismetSystemLibrary"), System))
	{
		return false;
	}
	TestNull(TEXT("a property's name"), PlaytestJson::FindProperty(System, Long));

	const auto Converts = [this, System](const TCHAR* Function, const TCHAR* Param, const FString& Text)
	{
		UFunction* Found = System->FindFunctionByName(Function);
		FProperty* Property = Found ? Found->FindPropertyByName(Param) : nullptr;
		if (!Property)
		{
			AddError(FString::Printf(TEXT("no %s.%s"), Function, Param));
			return false;
		}
		FStructOnScope Scope(Found);
		FString Error;
		return PlaytestJson::JsonToProperty(Property, Property->ContainerPtrToValuePtr<void>(Scope.GetStructMemory()),
			MakeShared<FJsonValueString>(Text), Error);
	};
	TestTrue(TEXT("a name"), Converts(TEXT("PrintString"), TEXT("Key"), TEXT("Line")));
	TestFalse(TEXT("a name too long"), Converts(TEXT("PrintString"), TEXT("Key"), Long));
	TestTrue(TEXT("a string that long stays"), Converts(TEXT("PrintString"), TEXT("InString"), Long));
	TestTrue(TEXT("a soft reference"), Converts(TEXT("Conv_SoftObjectReferenceToString"), TEXT("SoftObjectReference"),
		TEXT("/Game/Maps/Level.Level")));
	TestFalse(TEXT("a soft reference too long"), Converts(TEXT("Conv_SoftObjectReferenceToString"), TEXT("SoftObjectReference"),
		TEXT("/Game/") + Long + TEXT(".") + Long));
	TestTrue(TEXT("a struct as text"), Converts(TEXT("SetCollisionProfileNameProperty"), TEXT("Value"), TEXT("(Name=\"Pawn\")")));
	TestFalse(TEXT("a struct as text with a name too long"), Converts(TEXT("SetCollisionProfileNameProperty"), TEXT("Value"),
		TEXT("(Name=\"") + Long + TEXT("\")")));
	TestTrue(TEXT("an enum's value"), Converts(TEXT("SetEditorProperty"), TEXT("ChangeNotifyMode"), TEXT("Default")));
	TestFalse(TEXT("an enum's value too long"), Converts(TEXT("SetEditorProperty"), TEXT("ChangeNotifyMode"), Long));

	// A string stays a string until an engine function makes a name of it: the call is refused, by what the function
	// answers with or by what it calls the parameter, and not made.
	const auto Names = [this](const TCHAR* Library, const TCHAR* Function, const TCHAR* Param, const FString& Text)
	{
		UClass* Owner = FindObject<UClass>(nullptr, Library);
		UFunction* Found = Owner ? Owner->FindFunctionByName(Function) : nullptr;
		const FStrProperty* Property = Found ? CastField<FStrProperty>(Found->FindPropertyByName(Param)) : nullptr;
		if (!Property)
		{
			AddError(FString::Printf(TEXT("no string %s of %s.%s"), Param, Library, Function));
			return FString();
		}
		FStructOnScope Scope(Found);
		Property->SetPropertyValue_InContainer(Scope.GetStructMemory(), Text);
		return PlaytestRefusal::RefusedNames(Found, Scope.GetStructMemory());
	};
	const TCHAR* Strings = TEXT("/Script/Engine.KismetStringLibrary");
	const TCHAR* Statics = TEXT("/Script/Engine.GameplayStatics");
	TestFalse(TEXT("a string to a name, too long"), Names(Strings, TEXT("Conv_StringToName"), TEXT("InString"), Long).IsEmpty());
	TestTrue(TEXT("a string to a name"), Names(Strings, TEXT("Conv_StringToName"), TEXT("InString"), Half).IsEmpty());
	TestFalse(TEXT("a string to a soft path, too long"),
		Names(TEXT("/Script/Engine.KismetSystemLibrary"), TEXT("MakeSoftObjectPath"), TEXT("PathString"), Long).IsEmpty());
	TestFalse(TEXT("a string the function calls a key, too long"), Names(Statics, TEXT("HasOption"), TEXT("InKey"), Long).IsEmpty());
	TestTrue(TEXT("the string beside it stays"), Names(Statics, TEXT("HasOption"), TEXT("Options"), Long).IsEmpty());
	TestTrue(TEXT("a string to print stays"),
		Names(TEXT("/Script/Engine.KismetSystemLibrary"), TEXT("PrintString"), TEXT("InString"), Long).IsEmpty());
	TestTrue(TEXT("a string to join stays"), Names(Strings, TEXT("Concat_StrStr"), TEXT("A"), Long).IsEmpty());
	// Over every engine function loaded here that rc calls: none that answers with a name takes a long string.
	int32 Answering = 0;
	int32 Guarded = 0;
	int32 Taking = 0;
	for (TObjectIterator<UFunction> It; It; ++It)
	{
		const UClass* Owner = It->GetOwnerClass();
		if (!Owner || !Owner->HasAnyClassFlags(CLASS_Native) || It->HasAnyFunctionFlags(FUNC_Delegate)
			|| !PlaytestRefusal::Refused(Owner, It->GetFName(), EOp::Call).IsEmpty())
		{
			continue;
		}
		const FStrProperty* Input = nullptr;
		const FProperty* Return = It->GetReturnProperty();
		for (TFieldIterator<FProperty> P(*It); P && P->HasAnyPropertyFlags(CPF_Parm) && !Input; ++P)
		{
			Input = P->HasAnyPropertyFlags(CPF_ReturnParm) ? nullptr : CastField<FStrProperty>(*P);
		}
		if (!Input)
		{
			continue;
		}
		++Taking;
		FStructOnScope Scope(*It);
		Input->SetPropertyValue_InContainer(Scope.GetStructMemory(), Long);
		const bool bRefused = !PlaytestRefusal::RefusedNames(*It, Scope.GetStructMemory()).IsEmpty();
		Guarded += bRefused ? 1 : 0;
		if (Return && CastField<FNameProperty>(Return))
		{
			++Answering;
			TestTrue(FString::Printf(TEXT("%s.%s answers with a name and takes no long string"), *Owner->GetName(), *It->GetName()), bRefused);
		}
	}
	AddInfo(FString::Printf(TEXT("%d engine functions rc calls take a string: %d refuse a long one, %d of them answering with a name"),
		Taking, Guarded, Answering));
	TestTrue(TEXT("there are functions that make a name of a string"), Answering > 0);

	UPlaytestSubsystem* Bridge = UPlaytestSubsystem::Get();
	if (!TestNotNull(TEXT("the bridge"), Bridge))
	{
		return false;
	}
	{
		// The call itself: made with a long string, it would stop the editor here.
		TSharedRef<FJsonObject> CallParameters = MakeShared<FJsonObject>();
		CallParameters->SetStringField(TEXT("InString"), Long);
		TSharedRef<FJsonObject> Body = MakeShared<FJsonObject>();
		Body->SetStringField(TEXT("objectPath"), TEXT("/Script/Engine.Default__KismetStringLibrary"));
		Body->SetStringField(TEXT("functionName"), TEXT("Conv_StringToName"));
		Body->SetObjectField(TEXT("parameters"), CallParameters);
		TSharedRef<FJsonObject> Args = MakeShared<FJsonObject>();
		Args->SetStringField(TEXT("verb"), TEXT("call"));
		Args->SetObjectField(TEXT("body"), Body);
		PlaytestOps::Handle(*Bridge, 0, TEXT("rc"), Args);
	}
	const auto Rc = [Bridge](const TCHAR* Verb, const FString& Path, const TCHAR* Field, const FString& Member)
	{
		TSharedRef<FJsonObject> Body = MakeShared<FJsonObject>();
		Body->SetStringField(TEXT("objectPath"), Path);
		Body->SetStringField(Field, Member);
		TSharedRef<FJsonObject> Args = MakeShared<FJsonObject>();
		Args->SetStringField(TEXT("verb"), Verb);
		Args->SetObjectField(TEXT("body"), Body);
		PlaytestOps::Handle(*Bridge, 0, TEXT("rc"), Args);
	};
	const FString Library = TEXT("/Script/Engine.Default__KismetSystemLibrary");
	Rc(TEXT("call"), Library, TEXT("functionName"), Long);
	Rc(TEXT("call"), Long, TEXT("functionName"), TEXT("PrintString"));
	Rc(TEXT("property"), Library, TEXT("propertyName"), Long);
	Rc(TEXT("describe"), TEXT("/Game/") + Long, TEXT("functionName"), FString());
	return true;
}

IMPLEMENT_SIMPLE_AUTOMATION_TEST(FCluewrenRcValueKindsTest, "Cluewren.Rc.ValueKinds",
	EAutomationTestFlags::EditorContext | EAutomationTestFlags::EngineFilter)

// A value of the wrong kind is refused without the engine's LogJson error, which the log capture would report as the
// game's (the test fails on that error too); an interface takes only an object that implements it.
bool FCluewrenRcValueKindsTest::RunTest(const FString& Parameters)
{
	const auto Converts = [this](const TCHAR* Library, const TCHAR* Function, const TCHAR* Param, const TSharedPtr<FJsonValue>& Value)
	{
		UClass* Owner = FindObject<UClass>(nullptr, Library);
		UFunction* Found = Owner ? Owner->FindFunctionByName(Function) : nullptr;
		FProperty* Property = Found ? Found->FindPropertyByName(Param) : nullptr;
		if (!Property)
		{
			AddError(FString::Printf(TEXT("no %s of %s.%s"), Param, Library, Function));
			return false;
		}
		FStructOnScope Scope(Found);
		FString Error;
		return PlaytestJson::JsonToProperty(Property, Property->ContainerPtrToValuePtr<void>(Scope.GetStructMemory()), Value, Error);
	};
	const TCHAR* System = TEXT("/Script/Engine.KismetSystemLibrary");
	const TCHAR* Texts = TEXT("/Script/Engine.KismetTextLibrary");
	const TSharedPtr<FJsonValue> Object = MakeShared<FJsonValueObject>(MakeShared<FJsonObject>());
	const TSharedPtr<FJsonValue> List = MakeShared<FJsonValueArray>(TArray<TSharedPtr<FJsonValue>>());
	const TSharedPtr<FJsonValue> Null = MakeShared<FJsonValueNull>();
	for (const TSharedPtr<FJsonValue>& Wrong : {Object, List})
	{
		TestFalse(TEXT("a string"), Converts(System, TEXT("PrintString"), TEXT("InString"), Wrong));
		TestFalse(TEXT("a name"), Converts(System, TEXT("PrintString"), TEXT("Key"), Wrong));
		TestFalse(TEXT("a text"), Converts(Texts, TEXT("Conv_TextToString"), TEXT("InText"), Wrong));
		TestFalse(TEXT("a soft reference"), Converts(System, TEXT("Conv_SoftObjectReferenceToString"), TEXT("SoftObjectReference"), Wrong));
		TestFalse(TEXT("an interface"), Converts(System, TEXT("Conv_InterfaceToObject"), TEXT("Interface"), Wrong));
	}
	TestTrue(TEXT("a string from null"), Converts(System, TEXT("PrintString"), TEXT("InString"), Null));
	TestTrue(TEXT("a string from a number"), Converts(System, TEXT("PrintString"), TEXT("InString"), MakeShared<FJsonValueNumber>(3)));
	TestTrue(TEXT("a name from null"), Converts(System, TEXT("PrintString"), TEXT("Key"), Null));
	TestTrue(TEXT("a text from null"), Converts(Texts, TEXT("Conv_TextToString"), TEXT("InText"), Null));
	TestTrue(TEXT("a soft reference from null"), Converts(System, TEXT("Conv_SoftObjectReferenceToString"), TEXT("SoftObjectReference"), Null));
	// ui_act's text is read this way too; a UMG widget on screen to act on needs a game played, which no test here has.
	FString Read;
	TestFalse(TEXT("an object as text"), PlaytestJson::TextOf(Object, Read));
	TestFalse(TEXT("a list as text"), PlaytestJson::TextOf(List, Read));
	TestTrue(TEXT("null as text"), PlaytestJson::TextOf(Null, Read) && Read.IsEmpty());
	TestTrue(TEXT("a flag as text"), PlaytestJson::TextOf(MakeShared<FJsonValueBoolean>(true), Read) && Read == TEXT("true"));

	const TCHAR* PostProcess = TEXT("/Script/Engine.PostProcessComponent");
	const auto Blendable = [&Converts, PostProcess](const TSharedPtr<FJsonValue>& Value)
	{
		return Converts(PostProcess, TEXT("AddOrUpdateBlendable"), TEXT("InBlendableObject"), Value);
	};
	const auto Path = [](const TCHAR* Text) -> TSharedPtr<FJsonValue> { return MakeShared<FJsonValueString>(FString(Text)); };
	TestTrue(TEXT("an object that implements the interface"), Blendable(Path(TEXT("/Script/Engine.Default__Material"))));
	TestFalse(TEXT("an object that does not implement it"), Blendable(Path(TEXT("/Script/Engine.Default__KismetSystemLibrary"))));
	TestFalse(TEXT("an object that is not there"), Blendable(Path(TEXT("/Script/Engine.Default__NoSuchClassForCluewren"))));
	TestTrue(TEXT("none"), Blendable(Path(TEXT("None"))));
	TestTrue(TEXT("null"), Blendable(Null));
	TestTrue(TEXT("any object for an interface of any kind"),
		Converts(System, TEXT("Conv_InterfaceToObject"), TEXT("Interface"), Path(TEXT("/Script/Engine.Default__KismetSystemLibrary"))));

	UPlaytestSubsystem* Bridge = UPlaytestSubsystem::Get();
	if (!TestNotNull(TEXT("the bridge"), Bridge))
	{
		return false;
	}
	const TArray<TSharedPtr<FJsonValue>> Objects = {Object, List};
	for (const TCHAR* Op : {TEXT("transforms"), TEXT("watch")})
	{
		TSharedRef<FJsonObject> Args = MakeShared<FJsonObject>();
		Args->SetArrayField(TEXT("objects"), Objects);
		PlaytestOps::Handle(*Bridge, 0, Op, Args);
	}
	return true;
}

IMPLEMENT_SIMPLE_AUTOMATION_TEST(FCluewrenRcInheritedTest, "Cluewren.Rc.Inherited",
	EAutomationTestFlags::EditorContext | EAutomationTestFlags::EngineFilter)

// A function belongs to the class that declares it: a native class of a module rc reaches does not bring into reach
// what it inherits from a class of a refused one.
bool FCluewrenRcInheritedTest::RunTest(const FString& Parameters)
{
	using PlaytestRefusal::Refused;
	UClass* Saving = FindObject<UClass>(nullptr, TEXT("/Script/UnrealEd.EditorLoadingAndSavingUtils"));
	UClass* Factory = FindObject<UClass>(nullptr, TEXT("/Script/UnrealEd.ActorFactory"));
	UClass* Actor = FindObject<UClass>(nullptr, TEXT("/Script/Engine.Actor"));
	if (!TestNotNull(TEXT("EditorLoadingAndSavingUtils"), Saving) || !TestNotNull(TEXT("ActorFactory"), Factory)
		|| !TestNotNull(TEXT("Actor"), Actor))
	{
		return false;
	}
	UClass* OfEditor = NativeClass(GetTransientPackage(), Saving);
	UClass* OfFactory = NativeClass(GetTransientPackage(), Factory);
	UClass* OfEngine = NativeClass(GetTransientPackage(), Actor);
	const UFunction* Save = OfEditor->FindFunctionByName(TEXT("SaveDirtyPackages"));
	TestTrue(TEXT("SaveDirtyPackages is inherited from the editor's class"), Save && Save->GetOwnerClass() == Saving);
	TestTrue(TEXT("the class itself stays reachable"), Refused(OfEditor, NAME_None, EOp::Argument).IsEmpty());
	TestTrue(TEXT("C5 a function inherited from a class of the editor's modules is refused"),
		!Refused(OfEditor, TEXT("SaveDirtyPackages"), EOp::Call).IsEmpty());
	const UFunction* Teleport = OfEngine->FindFunctionByName(TEXT("K2_TeleportTo"));
	TestTrue(TEXT("K2_TeleportTo is inherited from Actor"), Teleport && Teleport->GetOwnerClass() == Actor);
	TestTrue(TEXT("a function inherited from the engine stays reachable"), Refused(OfEngine, TEXT("K2_TeleportTo"), EOp::Call).IsEmpty());
	const FProperty* Name = PlaytestJson::FindProperty(OfFactory, TEXT("DisplayName"));
	TestTrue(TEXT("DisplayName is inherited from the editor's class"), Name && Name->GetOwnerClass() == Factory);
	TestTrue(TEXT("C5 reading a property inherited from a class of the editor's modules is refused"),
		!Refused(OfFactory, TEXT("DisplayName"), EOp::Read).IsEmpty());
	TestTrue(TEXT("C5 writing a property inherited from a class of the editor's modules is refused"),
		!Refused(OfFactory, TEXT("DisplayName"), EOp::Write).IsEmpty());
	const FProperty* Tags = PlaytestJson::FindProperty(OfEngine, TEXT("Tags"));
	TestTrue(TEXT("Tags is inherited from Actor"), Tags && Tags->GetOwnerClass() == Actor);
	TestTrue(TEXT("a property inherited from the engine stays readable"), Refused(OfEngine, TEXT("Tags"), EOp::Read).IsEmpty());
	TestTrue(TEXT("a property inherited from the engine stays writable"), Refused(OfEngine, TEXT("Tags"), EOp::Write).IsEmpty());
	Discard(OfEditor);
	Discard(OfFactory);
	Discard(OfEngine);
	return true;
}

#if !UE_VERSION_OLDER_THAN(5, 9, 0)
IMPLEMENT_SIMPLE_AUTOMATION_TEST(FCluewrenRcToolRegistryTest, "Cluewren.Rc.ToolRegistry",
	EAutomationTestFlags::EditorContext | EAutomationTestFlags::EngineFilter)

// UE 5.9 enables its AI assistant by default, and with it a registry that runs any registered tool by its name (a
// shell, files, Python, console commands). rc is only asked whether it would call: no tool is run here.
bool FCluewrenRcToolRegistryTest::RunTest(const FString& Parameters)
{
	using PlaytestRefusal::Refused;
	UClass* Registry = Loaded(*this, TEXT("/Script/ToolsetRegistry.ToolsetRegistry"));
	UClass* Image = Loaded(*this, TEXT("/Script/ToolsetRegistry.ToolCallAsyncResultImage"));
	UClass* Result = Loaded(*this, TEXT("/Script/AsyncFunctionResult.AsyncFunctionResult"));
	UObject* Target = PlaytestJson::ResolveObject(TEXT("/Script/ToolsetRegistry.Default__ToolsetRegistry"));
	if (!Registry || !Image || !Result || !TestNotNull(TEXT("rc resolves the registry's defaults"), Target))
	{
		return false;
	}
	for (const TCHAR* Function : {TEXT("ExecuteTool"), TEXT("RegisterToolsetClass"), TEXT("GetAllToolsetJsonSchemas")})
	{
		TestNotNull(FString::Printf(TEXT("ToolsetRegistry.%s exists"), Function), Target->FindFunction(Function));
		TestTrue(FString::Printf(TEXT("C4 ToolsetRegistry.%s is refused"), Function), !Refused(Target, Function, EOp::Call).IsEmpty());
	}
	TestTrue(TEXT("C4 the registry as an argument is refused"), !Refused(Registry, NAME_None, EOp::Argument).IsEmpty());
	TestNotNull(TEXT("ToolCallAsyncResultImage.SetValue exists"), Image->FindFunctionByName(TEXT("SetValue")));
	TestTrue(TEXT("C4 another class of the registry's module is refused"),
		!Refused(Image->GetDefaultObject(), TEXT("SetValue"), EOp::Call).IsEmpty());

	// A name no loaded package has: one found by its name would be somebody else's to discard.
	UPackage* Neighbour = NewObject<UPackage>(nullptr,
		MakeUniqueObjectName(nullptr, UPackage::StaticClass(), TEXT("/Script/ToolsetRegistryNeighbour")), RF_Transient);
	UClass* Beside = NativeClass(Neighbour, UObject::StaticClass());
	UClass* Moved = NativeClass(Neighbour, Registry);
	UClass* Derived = NativeClass(Neighbour, Image);
	TestTrue(TEXT("a module whose name only begins with the registry's stays reachable"),
		Refused(Beside, NAME_None, EOp::Argument).IsEmpty());
	TestTrue(TEXT("C4 a registry class of another module is refused"), !Refused(Moved, NAME_None, EOp::Argument).IsEmpty());
	TestTrue(TEXT("a class of another module derived from one of the registry's stays reachable"),
		Refused(Derived, NAME_None, EOp::Argument).IsEmpty());
	TestTrue(TEXT("C4 the function it inherits from the registry's module is refused"),
		!Refused(Derived, TEXT("SetValue"), EOp::Call).IsEmpty());
	TestTrue(TEXT("C4 reading the property it inherits from the registry's module is refused"),
		!Refused(Derived, TEXT("Value"), EOp::Read).IsEmpty());
	TestTrue(TEXT("C4 writing the property it inherits from the registry's module is refused"),
		!Refused(Derived, TEXT("Value"), EOp::Write).IsEmpty());
	const FProperty* Error = PlaytestJson::FindProperty(Derived, TEXT("Error"));
	TestTrue(TEXT("Error is inherited from AsyncFunctionResult, a class of a module in reach"), Error && Error->GetOwnerClass() == Result);
	TestTrue(TEXT("a property it inherits from a module in reach stays readable"), Refused(Derived, TEXT("Error"), EOp::Read).IsEmpty());
	Discard(Beside);
	Discard(Moved);
	Discard(Derived);
	Neighbour->MarkAsGarbage();
	return true;
}
#endif

#endif
