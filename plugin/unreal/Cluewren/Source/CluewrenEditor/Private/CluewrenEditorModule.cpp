// Modified by Crane Valley: reduced to starting and stopping play for a run, which the agent starts over MCP: the panel, the
// session's run requests, the style and the toolbar are removed, and the editor keeps its pace while the brain is connected.
#include "CluewrenEditorNotes.h"
#include "Containers/Ticker.h"
#include "Editor.h"
#include "Editor/EditorEngine.h"
#include "EdGraph/EdGraphPin.h"
#include "Engine/Blueprint.h"
#include "Engine/BlueprintGeneratedClass.h"
#include "Engine/World.h"
#include "GameFramework/Actor.h"
#include "Kismet2/BlueprintEditorUtils.h"
#include "Kismet2/KismetEditorUtilities.h"
#include "Misc/AutomationTest.h"
#include "Modules/ModuleManager.h"
#include "PlayInEditorDataTypes.h"
#include "PlaytestLevels.h"
#include "PlaytestSubsystem.h"
#include "Settings/LevelEditorPlaySettings.h"
#include "UObject/Package.h"
#include "UObject/UObjectIterator.h"

namespace
{
	constexpr double SessionTimeout = 30.0;

	bool PieRunning()
	{
		return GEditor && GEditor->PlayWorld != nullptr;
	}

	const UWorld* PlayedWorld()
	{
		const UPlaytestSubsystem* Bridge = UPlaytestSubsystem::Get();
		return Bridge ? Bridge->GetGameWorld() : nullptr;
	}

	/** Play In Editor is up with a world to play in: the player's (a client of a dedicated server joins it after the
	 *  server's world has begun play). */
	bool PieReady()
	{
		const UWorld* World = PlayedWorld();
		return GEditor && GEditor->PlayWorld && World && World->HasBegunPlay();
	}

	int32 SessionSerial()
	{
		const UPlaytestSubsystem* Bridge = UPlaytestSubsystem::Get();
		return Bridge ? Bridge->GetSessionSerial() : 0;
	}

	/** Call Done once Condition holds (checked every tick), or with an error after the timeout. Dropped without a call once
	 *  the brain has begun another session: what was asked in one is never done or answered in the next. */
	void WaitFor(TFunction<bool()> Condition, TFunction<void(const FString&)> Done, TFunction<FString()> Ended = nullptr)
	{
		const double Start = FPlatformTime::Seconds();
		const int32 Serial = SessionSerial();
		FTSTicker::GetCoreTicker().AddTicker(FTickerDelegate::CreateLambda([Condition, Done, Ended, Start, Serial](float)
		{
			if (SessionSerial() != Serial)
			{
				return false;
			}
			if (Condition())
			{
				Done(FString());
				return false;
			}
			if (const FString Why = Ended ? Ended() : FString(); !Why.IsEmpty())
			{
				Done(Why);
				return false;
			}
			if (FPlatformTime::Seconds() - Start > SessionTimeout)
			{
				const UPlaytestSubsystem* Bridge = UPlaytestSubsystem::Get();
				const FString Problem = Bridge ? Bridge->GetPlayProblem() : FString();
				Done(Problem.IsEmpty() ? FString(TEXT("Timed out waiting for the play session"))
					: FString::Printf(TEXT("Timed out waiting for the play session: %s"), *Problem));
				return false;
			}
			return true;
		}));
	}

	FString LevelMismatch(const FString& Requested, const FString& Playing)
	{
		return Requested.IsEmpty() || Requested.Equals(Playing, ESearchCase::IgnoreCase) ? FString()
			: FString::Printf(TEXT("Play In Editor is running %s. Stop it and start a new run in %s"), *Playing, *Requested);
	}

	// The editor asks about these before it plays, in a modal window that also stops the bridge until someone answers.
	FString BrokenBlueprints()
	{
		TArray<FString> Names;
		for (TObjectIterator<UBlueprint> It; It; ++It)
		{
			if (IsValid(*It) && It->Status == BS_Error && It->bDisplayCompilePIEWarning && !It->GetPackage()->HasAnyPackageFlags(PKG_ForDiffing))
			{
				Names.Add(It->GetName());
			}
		}
		return FString::Join(Names, TEXT(", "));
	}

	TArray<UBlueprint*> ChangedBlueprints()
	{
		TArray<UBlueprint*> Changed;
		for (TObjectIterator<UBlueprint> It; It; ++It)
		{
			if (IsValid(*It) && !It->IsUpToDate() && It->IsPossiblyDirty() && It->Status != BS_Unknown
				&& !It->GetPackage()->HasAnyPackageFlags(PKG_ForDiffing) && !FBlueprintEditorUtils::IsDataOnlyBlueprint(*It))
			{
				Changed.Add(*It);
			}
		}
		return Changed;
	}

	FString CompileChanged()
	{
		const bool bAsks = !GetDefault<ULevelEditorPlaySettings>()->AutoRecompileBlueprints;
		TArray<FString> Asked;
		for (UBlueprint* Blueprint : ChangedBlueprints())
		{
			if (bAsks)
			{
				Asked.Add(Blueprint->GetName());
			}
			else if (!Blueprint->IsUpToDate())
			{
				FKismetEditorUtilities::CompileBlueprint(Blueprint, EBlueprintCompileOptions::SkipGarbageCollection);
			}
		}
		return FString::Join(Asked, TEXT(", "));
	}

	/** Play In Editor, in the level Map when given (else the one open in the editor). Another level plays through
	 *  the play session's map override, as Movie Render Queue's PIE renders do: the editor keeps its own level open,
	 *  unsaved changes and all. */
	void StartPie(const FString& Map, TFunction<void(bool, const FString&)> Done)
	{
		if (PieReady())
		{
			Done(true, LevelMismatch(Map, PlaytestLevels::PackageOf(PlayedWorld())));
			return;
		}
		FString Package = Map;
		if (!PieRunning() && !GEditor->IsPlaySessionRequestQueued())
		{
			const UPlaytestSubsystem* Bridge = UPlaytestSubsystem::Get();
			if (Package.IsEmpty() && Bridge && !Bridge->GetStartMap().IsEmpty())
			{
				FString Error;
				if (!PlaytestLevels::Resolve(Bridge->GetStartMap(), Package, Error))
				{
					Done(false, Error);
					return;
				}
			}
			const FString Changed = CompileChanged();
			if (!Changed.IsEmpty())
			{
				Done(false, FString::Printf(TEXT("Play In Editor would ask in a window whether to compile changed Blueprints: %s. Compile ")
					TEXT("them in the editor, or press Play yourself first"), *Changed));
				return;
			}
			const FString Broken = BrokenBlueprints();
			if (!Broken.IsEmpty())
			{
				Done(false, FString::Printf(TEXT("Play In Editor doesn't start while Blueprints have compile errors: %s. Fix them, ")
					TEXT("or press Play yourself first"), *Broken));
				return;
			}
			FRequestPlaySessionParams Params;
			if (!Package.IsEmpty() && Package != PlaytestLevels::EditorLevel())  // (the open one plays as it is, unsaved)
			{
				Params.GlobalMapOverride = PlaytestLevels::ObjectPath(Package);
			}
			GEditor->RequestPlaySession(Params);
		}
		WaitFor(&PieReady, [Done, Package](const FString& Error)
		{
			Done(PieRunning(), Error.IsEmpty() ? LevelMismatch(Package, PlaytestLevels::PackageOf(PlayedWorld())) : Error);
		}, []()
		{
			return FString(GEditor->IsPlaySessionInProgress() ? TEXT("")
				: TEXT("The editor canceled the play session. Its Message Log says why: press Play there, and try again once the game runs"));
		});
	}

	void StopPie(TFunction<void(bool, const FString&)> Done)
	{
		if (!PieRunning())
		{
			Done(false, FString());
			return;
		}
		GEditor->RequestEndPlayMap();
		WaitFor([]() { return !PieRunning(); }, [Done](const FString& Error) { Done(PieRunning(), Error); });
	}

	void HandleSession(const FString& Action, const FString& Map, TFunction<void(bool, const FString&)> Done)
	{
		if (!GEditor)
		{
			Done(false, TEXT("No editor"));
			return;
		}
		if (Action == TEXT("start"))
		{
			StartPie(Map, Done);
		}
		else if (Action == TEXT("stop"))
		{
			StopPie(Done);
		}
		else if (Action == TEXT("restart"))
		{
			FString Package, Error;
			if (!Map.IsEmpty() && !PlaytestLevels::Resolve(Map, Package, Error))
			{
				Done(PieRunning(), Error);  // (before stopping: a level that can't play leaves the game as it is)
				return;
			}
			StopPie([Map, Done](bool, const FString& Error)
			{
				if (!Error.IsEmpty())
				{
					Done(PieRunning(), Error);
					return;
				}
				StartPie(Map, Done);
			});
		}
		else
		{
			Done(PieRunning(), FString());
		}
	}
}

#if WITH_DEV_AUTOMATION_TESTS
IMPLEMENT_SIMPLE_AUTOMATION_TEST(FCluewrenRunningLevelTest, "Cluewren.Session.RunningLevel",
	EAutomationTestFlags::EditorContext | EAutomationTestFlags::EngineFilter)

bool FCluewrenRunningLevelTest::RunTest(const FString& Parameters)
{
	const FString Playing = TEXT("/Game/Maps/Current");
	TestTrue(TEXT("A start without a level can use the running level"), LevelMismatch(FString(), Playing).IsEmpty());
	TestTrue(TEXT("The running level is matched by package name"), LevelMismatch(TEXT("/game/maps/current"), Playing).IsEmpty());
	const FString Requested = TEXT("/Game/Other/Current");
	const FString Error = LevelMismatch(Requested, Playing);
	TestTrue(TEXT("A different package with the same level name is refused"), Error.Contains(Requested) && Error.Contains(Playing));
	return true;
}

IMPLEMENT_SIMPLE_AUTOMATION_TEST(FCluewrenBrokenBlueprintTest, "Cluewren.Session.BrokenBlueprint",
	EAutomationTestFlags::EditorContext | EAutomationTestFlags::EngineFilter)

bool FCluewrenBrokenBlueprintTest::RunTest(const FString& Parameters)
{
	UBlueprint* Broken = NewObject<UBlueprint>(GetTransientPackage(), TEXT("BP_CluewrenBroken"), RF_Transient);
	Broken->Status = BS_Error;
	Broken->bDisplayCompilePIEWarning = true;
	const TSharedRef<TOptional<FString>> Answer = MakeShared<TOptional<FString>>();
	HandleSession(TEXT("start"), FString(), [Answer](bool, const FString& Error) { *Answer = Error; });
	const FString Error = Answer->Get(FString());
	TestTrue(TEXT("A start with a broken Blueprint is answered at once: ") + Error, Answer->IsSet());
	TestTrue(TEXT("The answer names the Blueprint"), Error.Contains(TEXT("BP_CluewrenBroken")));
	TestFalse(TEXT("No play session is asked for"), GEditor->IsPlaySessionRequestQueued());
	GEditor->CancelRequestPlaySession();
	Broken->Status = BS_UpToDate;
	Broken->bDisplayCompilePIEWarning = false;
	TestFalse(TEXT("A Blueprint that compiles isn't named"), BrokenBlueprints().Contains(TEXT("BP_CluewrenBroken")));
	Broken->MarkAsGarbage();
	return true;
}

IMPLEMENT_SIMPLE_AUTOMATION_TEST(FCluewrenChangedBlueprintTest, "Cluewren.Session.ChangedBlueprint",
	EAutomationTestFlags::EditorContext | EAutomationTestFlags::EngineFilter)

bool FCluewrenChangedBlueprintTest::RunTest(const FString& Parameters)
{
	AddExpectedMessage(TEXT("BP_CluewrenChanged|cannot be hashed"), EAutomationExpectedMessageFlags::Contains, -1);
	UBlueprint* Changed = FKismetEditorUtilities::CreateBlueprint(AActor::StaticClass(), CreatePackage(TEXT("/Temp/CluewrenNotes/BP_CluewrenChanged")),
		TEXT("BP_CluewrenChanged"), BPTYPE_Normal, UBlueprint::StaticClass(), UBlueprintGeneratedClass::StaticClass());
	FKismetEditorUtilities::CompileBlueprint(Changed);
	FEdGraphPinType SetOfTexts;
	SetOfTexts.PinCategory = TEXT("text");
	SetOfTexts.ContainerType = EPinContainerType::Set;
	FBPVariableDescription& Variable = Changed->NewVariables.AddDefaulted_GetRef();
	Variable.VarName = TEXT("Broken");
	Variable.VarGuid = FGuid::NewGuid();
	Variable.VarType = SetOfTexts;
	Changed->Status = BS_Dirty;

	bool& bCompiles = GetMutableDefault<ULevelEditorPlaySettings>()->AutoRecompileBlueprints;
	const TGuardValue<bool> Before(bCompiles, false);
	const auto Start = []()
	{
		const TSharedRef<FString> Answer = MakeShared<FString>();
		HandleSession(TEXT("start"), FString(), [Answer](bool, const FString& Error) { *Answer = Error; });
		if (GEditor->IsPlaySessionRequestQueued())
		{
			GEditor->CancelRequestPlaySession();
			*Answer = TEXT("play was asked for");
		}
		return *Answer;
	};
	const FString Asks = Start();
	TestTrue(TEXT("a changed Blueprint the editor would ask about: ") + Asks, Asks.Contains(TEXT("whether to compile changed Blueprints: BP_CluewrenChanged")));
	bCompiles = true;
	const FString Breaks = Start();
	TestTrue(TEXT("a changed Blueprint that doesn't compile: ") + Breaks, Breaks.Contains(TEXT("have compile errors: BP_CluewrenChanged")));
	Changed->Status = BS_UpToDate;
	Changed->bDisplayCompilePIEWarning = false;
	Changed->ClearFlags(RF_Public | RF_Standalone);
	Changed->MarkAsGarbage();
	return true;
}

IMPLEMENT_SIMPLE_AUTOMATION_TEST(FCluewrenCanceledPlayTest, "Cluewren.Session.Canceled",
	EAutomationTestFlags::EditorContext | EAutomationTestFlags::EngineFilter)

bool FCluewrenCanceledPlayTest::RunTest(const FString& Parameters)
{
	const TSharedRef<TOptional<FString>> Answer = MakeShared<TOptional<FString>>();
	HandleSession(TEXT("start"), FString(), [Answer](bool, const FString& Error) { *Answer = Error; });
	TestTrue(TEXT("play is asked for"), GEditor->IsPlaySessionRequestQueued());
	GEditor->CancelRequestPlaySession();
	ADD_LATENT_AUTOMATION_COMMAND(FFunctionLatentCommand([this, Answer, Start = FPlatformTime::Seconds()]()
	{
		if (!Answer->IsSet() && FPlatformTime::Seconds() - Start < 10.0)
		{
			return false;
		}
		const FString Error = Answer->Get(FString());
		TestTrue(TEXT("the wait ends with the session: ") + Error, Error.Contains(TEXT("canceled the play session")));
		return true;
	}));
	return true;
}
#endif

class FCluewrenEditorModule : public IModuleInterface
{
public:
	virtual void StartupModule() override
	{
		if (UPlaytestSubsystem* Bridge = UPlaytestSubsystem::Get())
		{
			Bridge->SessionHandler = &HandleSession;
			Bridge->SessionRequested = []() { return GEditor && GEditor->IsPlaySessionRequestQueued(); };
			Bridge->SessionNotes = [this]() { return CluewrenSessionNotes(Reloaded); };
		}
		// None is Live Coding, which patches every changed module in place. Hot Reload writes a new file, and its own time counts.
		ReloadHandle = FCoreUObjectDelegates::ReloadCompleteDelegate.AddLambda([this](EReloadCompleteReason Reason)
		{
			if (Reason == EReloadCompleteReason::None)
			{
				Reloaded = FDateTime::UtcNow();
			}
		});
		if (GEditor)
		{
			// While the brain is here the editor doesn't slow down: "Use Less CPU when in Background", on by default, drops an
			// unfocused editor to a few frames a second, and the agent would play at that pace. The user's preference stays.
			UEditorEngine::FShouldDisableCPUThrottling KeepPlaying = UEditorEngine::FShouldDisableCPUThrottling::CreateLambda([]()
			{
				const UPlaytestSubsystem* Bridge = UPlaytestSubsystem::Get();
				return Bridge && Bridge->IsConnected();
			});
			ThrottleHandle = KeepPlaying.GetHandle();
			GEditor->ShouldDisableCPUThrottlingDelegates.Add(MoveTemp(KeepPlaying));
		}
	}

	virtual void ShutdownModule() override
	{
		FCoreUObjectDelegates::ReloadCompleteDelegate.Remove(ReloadHandle);
		if (UObjectInitialized())
		{
			if (UPlaytestSubsystem* Bridge = UPlaytestSubsystem::Get())
			{
				Bridge->SessionHandler = nullptr;
				Bridge->SessionRequested = nullptr;
				Bridge->SessionNotes = nullptr;
			}
		}
		if (GEditor)
		{
			GEditor->ShouldDisableCPUThrottlingDelegates.RemoveAll(
				[this](const UEditorEngine::FShouldDisableCPUThrottling& Delegate) { return Delegate.GetHandle() == ThrottleHandle; });
		}
	}

private:
	FDelegateHandle ThrottleHandle;
	FDelegateHandle ReloadHandle;
	FDateTime Reloaded = FDateTime::MinValue();
};

IMPLEMENT_MODULE(FCluewrenEditorModule, CluewrenEditor)
