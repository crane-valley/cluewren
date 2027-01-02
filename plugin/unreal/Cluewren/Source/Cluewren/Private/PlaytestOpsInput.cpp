// Modified by Crane Valley: renamed for Cluewren.
// `input`, `move` and `key`: the player's hands. Input actions fired by name (Enhanced Input, or
// a legacy action mapping), movement input added to the pawn, and keys, buttons, mouse movement and sticks sent as
// the devices would, held between frames until released or their lease runs out (TickKeys).

#include "PlaytestOps.h"

#include "Engine/GameViewportClient.h"
#include "EnhancedInputSubsystems.h"
#include "GameFramework/InputSettings.h"
#include "GameFramework/Pawn.h"
#include "GameFramework/PlayerController.h"
#include "GameFramework/PlayerInput.h"
#include "InputAction.h"
#include "Misc/App.h"
#include "Misc/EngineVersionComparison.h"
#include "PlaytestJson.h"
#if !UE_VERSION_OLDER_THAN(5, 6, 0)
#include "InputKeyEventArgs.h"
#endif

namespace PlaytestOps
{
namespace
{
	// A tap (a quick press) stays down this long and across this many engine frames: input read once a frame
	// (Enhanced Input's triggers) misses a press and release that land in the same frame, as a slow frame allows
	constexpr double TapSeconds = 0.05;
	constexpr uint64 TapFrames = 2;

	const TCHAR* const KeyIgnored = TEXT("Not sent: the game gives its input to its UI only (input mode UI Only) and ignores keys ")
		TEXT("and the mouse now. Use game.UiAct, or close the menu first");

	bool IgnoresKeys(const APlayerController* PC)
	{
		UGameViewportClient* Viewport = PC && PC->GetWorld() ? PC->GetWorld()->GetGameViewport() : nullptr;
		return Viewport && Viewport->IgnoreInput();
	}

	bool TapDone(const FPending& P, double Now, uint64 StartFrame)
	{
		return Now - P.StartReal >= P.Seconds && GFrameCounter - StartFrame >= TapFrames;
	}

	// The actions `input` holds, kept so that letting go of everything (`key` with release_all, a brain that is gone)
	// lets go of them as well: the engine goes on injecting a held action by itself. Before 5.3 Enhanced Input has no
	// continuous injection, and an action held is injected again every frame (TickKeys) instead
	struct FHeldAction
	{
		TWeakObjectPtr<UEnhancedInputLocalPlayerSubsystem> Subsystem;
		TWeakObjectPtr<UInputAction> Action;
		FInputActionValue Value;
	};
	TArray<FHeldAction> HeldActions;

	void StopAction(const FHeldAction& Held)
	{
#if !UE_VERSION_OLDER_THAN(5, 3, 0)
		UEnhancedInputLocalPlayerSubsystem* Subsystem = Held.Subsystem.Get();
		const UInputAction* Action = Held.Action.Get();
		if (Subsystem && Action)
		{
			Subsystem->StopContinuousInputInjectionForAction(Action);
		}
#endif
	}

	// The keys legacy action mappings hold down ("legacy:<Name>" with mode hold)
	TArray<FKey> HeldLegacyKeys;
	TWeakObjectPtr<APlayerController> LegacyController;

	// Goes up when everything is let go: a `move` begun before then ends
	uint32 MovesEnded = 0;

	// A key event into the player controller, built as the FInputKeyParams overload of InputKey (deprecated in 5.6)
	// built it: no viewport, input device or timestamp. Amount is how far the key is down (an axis: its value)
	void SendInput(APlayerController* PC, const FKey& Key, EInputEvent Event, float Amount, float DeltaTime, int32 NumSamples)
	{
#if UE_VERSION_OLDER_THAN(5, 6, 0)
		FInputKeyParams Params;
		Params.Key = Key;
		Params.Event = Event;
		Params.Delta = FVector(Amount, 0.0, 0.0);
		Params.DeltaTime = DeltaTime;
		Params.NumSamples = NumSamples;
		PC->InputKey(Params);
#else
		FInputKeyEventArgs Args(nullptr, INPUTDEVICEID_NONE, Key, Amount, DeltaTime, NumSamples, 0u);
		Args.Event = Event;
		PC->InputKey(Args);
#endif
	}

	void SendKey(APlayerController* PC, const FKey& Key, EInputEvent Event)
	{
		SendInput(PC, Key, Event, Event == IE_Released ? 0.0f : 1.0f, 1.0f / 60.0f, 0);
	}

	// The quick presses that are down. Each is let go by its pending op, which stands still while the brain is away and
	// is dropped when another session begins: a brain that is gone lets go of them too
	struct FTap
	{
		uint32 Id = 0;
		TWeakObjectPtr<APlayerController> Controller;
		FKey Key;
	};
	TArray<FTap> Taps;
	uint32 TapsBegun = 0;

	uint32 BeginTap(APlayerController* PC, const FKey& Key)
	{
		SendKey(PC, Key, IE_Pressed);
		Taps.Add({++TapsBegun, PC, Key});
		return TapsBegun;
	}

	void EndTap(uint32 Id, bool bRelease)
	{
		const int32 At = Taps.IndexOfByPredicate([Id](const FTap& Tap) { return Tap.Id == Id; });
		if (At == INDEX_NONE)
		{
			return;  // let go already, with everything
		}
		APlayerController* PC = Taps[At].Controller.Get();
		if (PC && bRelease)
		{
			SendKey(PC, Taps[At].Key, IE_Released);
		}
		Taps.RemoveAt(At);
	}

	bool HeldByKey(const APlayerController* PC, const FKey& Key);

	// What `input` and `move` hold, and with bTaps the quick presses; the keys `key` holds are ReleaseHeldKeys'
	void ReleaseInputs(bool bTaps)
	{
		for (const FHeldAction& Held : HeldActions)
		{
			StopAction(Held);
		}
		HeldActions.Reset();
		if (bTaps)
		{
			for (const FTap& Tap : Taps)
			{
				APlayerController* PC = Tap.Controller.Get();
				// A key that is held as well goes up once, with the holds
				if (PC && !HeldByKey(PC, Tap.Key) && !(PC == LegacyController.Get() && HeldLegacyKeys.Contains(Tap.Key)))
				{
					SendKey(PC, Tap.Key, IE_Released);
				}
			}
			Taps.Reset();
		}
		if (APlayerController* PC = LegacyController.Get())
		{
			for (const FKey& Key : HeldLegacyKeys)
			{
				SendKey(PC, Key, IE_Released);
			}
		}
		HeldLegacyKeys.Reset();
		++MovesEnded;
	}

	// (IE_Pressed: the event the FInputKeyParams overload sent an axis value with)
	void SendAxis(APlayerController* PC, const FKey& Key, float Delta, float DeltaTime)
	{
		SendInput(PC, Key, IE_Pressed, Delta, DeltaTime, 1);
	}

	/** A legacy action mapping ("legacy:<Name>"): press its key through the player controller, as the
	 *  keyboard would (the game's action events fire from it); release it a moment later, or on "release". */
	void LegacyInput(UPlaytestSubsystem& Bridge, int64 Id, const FString& Name, const FString& Mode)
	{
		APlayerController* PC = PlayerController(Bridge.GetGameWorld());
		if (!PC)
		{
			Bridge.RespondError(Id, TEXT("No player controller"));
			return;
		}
		FKey Key;
		for (const FInputActionKeyMapping& Mapping : UInputSettings::GetInputSettings()->GetActionMappings())
		{
			if (Mapping.ActionName.ToString() == Name && (!Key.IsValid() || (Key.IsMouseButton() && !Mapping.Key.IsMouseButton())))
			{
				Key = Mapping.Key;  // a keyboard key before a mouse button, as a player would press
			}
		}
		if (!Key.IsValid())
		{
			Bridge.RespondError(Id, FString::Printf(TEXT("No input mapping named %s"), *Name));
			return;
		}
		if (Mode == TEXT("release"))
		{
			SendKey(PC, Key, IE_Released);
			HeldLegacyKeys.Remove(Key);
			Bridge.Respond(Id, Obj(MakeShared<FJsonObject>()));
			return;
		}
		if (IgnoresKeys(PC))
		{
			Bridge.RespondError(Id, KeyIgnored, 409);
			return;
		}
		if (Mode == TEXT("hold"))
		{
			SendKey(PC, Key, IE_Pressed);
			if (LegacyController.Get() != PC)
			{
				HeldLegacyKeys.Reset();
				LegacyController = PC;
			}
			HeldLegacyKeys.AddUnique(Key);
			Bridge.Respond(Id, Obj(MakeShared<FJsonObject>()));
			return;
		}
		const uint32 Tap = BeginTap(PC, Key);
		FPending Pending;
		Pending.Id = Id;
		Pending.Op = TEXT("input");
		Pending.StartReal = FPlatformTime::Seconds();
		Pending.Seconds = TapSeconds;
		Pending.Tick = [&Bridge, Tap, StartFrame = GFrameCounter](FPending& P, double Now)
		{
			if (!TapDone(P, Now, StartFrame))
			{
				return false;
			}
			EndTap(Tap, true);
			Bridge.Respond(P.Id, Obj(MakeShared<FJsonObject>()));
			return true;
		};
		Bridge.AddPending(MoveTemp(Pending));
	}
}

	void SendMouseMove(APlayerController* PC, double Right, double Up)
	{
		if (IgnoresKeys(PC))
		{
			return;
		}
		if (Right != 0.0)
		{
			SendAxis(PC, EKeys::MouseX, (float)Right, FApp::GetDeltaTime());
		}
		if (Up != 0.0)
		{
			SendAxis(PC, EKeys::MouseY, (float)Up, FApp::GetDeltaTime());
		}
	}

	void Input(UPlaytestSubsystem& Bridge, int64 Id, const TSharedPtr<FJsonObject>& Args)
	{
		UWorld* World = Bridge.GetGameWorld();
		if (StringField(Args, TEXT("action")).StartsWith(TEXT("legacy:")))
		{
			LegacyInput(Bridge, Id, StringField(Args, TEXT("action")).Mid(7), StringField(Args, TEXT("mode")));
			return;
		}
		UEnhancedInputLocalPlayerSubsystem* Subsystem = InputSubsystem(World);
		if (!Subsystem)
		{
			Bridge.RespondError(Id, TEXT("No local player with Enhanced Input"));
			return;
		}
		const FString Path = StringField(Args, TEXT("action"));
		UInputAction* Action = Cast<UInputAction>(PlaytestJson::ResolveObject(Path));
		if (!Action)
		{
			Bridge.RespondError(Id, Missing(Path));
			return;
		}
		const FString Mode = StringField(Args, TEXT("mode"));
		TSharedPtr<FJsonObject> ValueJson = ObjectField(Args, TEXT("value"));
		const FVector V = ValueJson.IsValid() ? VectorField(Args, TEXT("value")) : FVector(1, 0, 0);
		const FInputActionValue Value(Action->ValueType, V);
		const TArray<UInputModifier*> Modifiers;
		const TArray<UInputTrigger*> Triggers;
		const auto Same = [Subsystem, Action](const FHeldAction& Held) { return Held.Subsystem.Get() == Subsystem && Held.Action.Get() == Action; };
		if (Mode == TEXT("hold"))
		{
			HeldActions.RemoveAll(Same);
			HeldActions.Add({Subsystem, Action, Value});
#if UE_VERSION_OLDER_THAN(5, 3, 0)
			Subsystem->InjectInputForAction(Action, Value, Modifiers, Triggers);
#else
			Subsystem->StartContinuousInputInjectionForAction(Action, Value, Modifiers, Triggers);
#endif
		}
		else if (Mode == TEXT("release"))
		{
			HeldActions.RemoveAll(Same);
#if !UE_VERSION_OLDER_THAN(5, 3, 0)
			Subsystem->StopContinuousInputInjectionForAction(Action);
#endif
		}
		else
		{
			Subsystem->InjectInputForAction(Action, Value, Modifiers, Triggers);
		}
		Bridge.Respond(Id, Obj(MakeShared<FJsonObject>()));
	}

	void Move(UPlaytestSubsystem& Bridge, int64 Id, const TSharedPtr<FJsonObject>& Args)
	{
		UWorld* World = Bridge.GetGameWorld();
		APlayerController* PC = PlayerController(World);
		APawn* Pawn = PC ? PC->GetPawn() : nullptr;
		if (!Pawn)
		{
			Bridge.RespondError(Id, TEXT("No player pawn"));
			return;
		}
		const FVector Direction = VectorField(Args, TEXT("direction"));
		const double Scale = NumberField(Args, TEXT("scale"), 1.0);
		TWeakObjectPtr<APawn> WeakPawn(Pawn);
		const FVector Start = Pawn->GetActorLocation();
		FPending Pending;
		Pending.Id = Id;
		Pending.Op = TEXT("move");
		Pending.StartReal = FPlatformTime::Seconds();
		Pending.Seconds = NumberField(Args, TEXT("seconds"), 0.35);
		Pending.Tick = [&Bridge, WeakPawn, Direction, Scale, Start, Begun = MovesEnded](FPending& P, double Now)
		{
			APawn* Current = WeakPawn.Get();
			if (Current && Begun == MovesEnded && Now - P.StartReal < P.Seconds)
			{
				Current->AddMovementInput(Direction, (float)Scale, true);
				return false;
			}
			TSharedRef<FJsonObject> Result = MakeShared<FJsonObject>();
			const double Moved = Current ? FVector::Dist2D(Current->GetActorLocation(), Start) : 0.0;
			Result->SetField(TEXT("moved"), PlaytestJson::Number(FMath::RoundToDouble(Moved * 10) / 10));
			Bridge.Respond(P.Id, Obj(Result));
			return true;
		};
		Bridge.AddPending(MoveTemp(Pending));
	}

	// --- keys: the player's hands -------------------------------------------------------------------
	// Keyboard keys, mouse buttons, mouse movement and gamepad sticks go in as the devices would send them
	// (APlayerController::InputKey, see SendInput), so the game's own mappings, contexts, modifiers and sensitivity apply,
	// and a key does nothing while the game doesn't map it. A held key stays down, and a held axis keeps its
	// value every frame, until released, until the brain stops renewing it (the lease: a brain gone quiet
	// leaves nothing held), or until the session ends.

namespace
{
	struct FHeldKey
	{
		FKey Key;
		float Value = 1.0f;
		bool bAxis = false;
		bool bRate = false;  // an axis value per second (mouse movement): sent as Value * frame time each frame
		double Renewed = 0.0;
		double Until = 0.0;  // a timed hold: let go at this game time (world seconds), needing no renewal; 0: leased
	};
	TMap<FName, FHeldKey> HeldKeys;
	TWeakObjectPtr<APlayerController> KeysController;
	double KeyLeaseSeconds = 1.0;

	bool HeldByKey(const APlayerController* PC, const FKey& Key)
	{
		return PC == KeysController.Get() && HeldKeys.Contains(Key.GetFName());
	}

	void ReleaseHeldKeys(APlayerController* PC)
	{
		if (PC)
		{
			for (const TPair<FName, FHeldKey>& Pair : HeldKeys)
			{
				if (!Pair.Value.bAxis)
				{
					SendKey(PC, Pair.Value.Key, IE_Released);
				}
			}
		}
		HeldKeys.Reset();
	}
}

	static FKey KeyNamed(const FString& Given)
	{
		static const TMap<FString, FKey> Aliases = {
			{ TEXT("Space"), EKeys::SpaceBar }, { TEXT("Ctrl"), EKeys::LeftControl }, { TEXT("Control"), EKeys::LeftControl },
			{ TEXT("Shift"), EKeys::LeftShift }, { TEXT("Alt"), EKeys::LeftAlt }, { TEXT("Esc"), EKeys::Escape },
			{ TEXT("Return"), EKeys::Enter }, { TEXT("LMB"), EKeys::LeftMouseButton }, { TEXT("RMB"), EKeys::RightMouseButton },
			{ TEXT("MMB"), EKeys::MiddleMouseButton }, { TEXT("0"), EKeys::Zero }, { TEXT("1"), EKeys::One },
			{ TEXT("2"), EKeys::Two }, { TEXT("3"), EKeys::Three }, { TEXT("4"), EKeys::Four }, { TEXT("5"), EKeys::Five },
			{ TEXT("6"), EKeys::Six }, { TEXT("7"), EKeys::Seven }, { TEXT("8"), EKeys::Eight }, { TEXT("9"), EKeys::Nine },
		};
		const FString Name = Given.TrimStartAndEnd();
		const FKey Key = PlaytestJson::FitsName(Name) ? FKey(*Name) : FKey();
		const FKey* Alias = Key.IsValid() ? nullptr : Aliases.Find(Name);
		return Alias ? *Alias : Key;
	}

	void KeyOp(UPlaytestSubsystem& Bridge, int64 Id, const TSharedPtr<FJsonObject>& Args)
	{
		APlayerController* PC = PlayerController(Bridge.GetGameWorld());
		const FString Mode = StringField(Args, TEXT("mode"));
		double Lease = 0.0;
		if (Args->TryGetNumberField(TEXT("lease"), Lease) && Lease > 0.0)
		{
			KeyLeaseSeconds = FMath::Clamp(Lease, 0.2, 10.0);
		}
		if (Mode == TEXT("release_all"))
		{
			// A quick press is left to its own pending op: released in the frame it went down, a keyboard key's or mouse
			// button's press never reaches an Enhanced Input action before 5.8, and the kit sends release_all at the end of
			// every probe and option
			ReleaseInputs(false);
			ReleaseHeldKeys(PC == KeysController.Get() ? PC : nullptr);
			Bridge.Respond(Id, Obj(MakeShared<FJsonObject>()));
			return;
		}
		if (!PC)
		{
			Bridge.RespondError(Id, TEXT("No player controller"));
			return;
		}
		if (KeysController.Get() != PC)
		{
			HeldKeys.Reset();  // a new session: nothing of the old one is held
			KeysController = PC;
		}
		const FKey Key = KeyNamed(StringField(Args, TEXT("key")));
		if (!Key.IsValid())
		{
			Bridge.RespondError(Id, FString::Printf(TEXT("Unknown key %s"), *StringField(Args, TEXT("key"))));
			return;
		}
		double Value = 1.0;
		Args->TryGetNumberField(TEXT("value"), Value);
		bool bRate = false;
		Args->TryGetBoolField(TEXT("rate"), bRate);
		const bool bAxis = Key.IsAxis1D();
		if (Mode == TEXT("release"))
		{
			if (const FHeldKey* Held = HeldKeys.Find(Key.GetFName()))
			{
				if (!Held->bAxis)
				{
					SendKey(PC, Key, IE_Released);
				}
				HeldKeys.Remove(Key.GetFName());
			}
			Bridge.Respond(Id, Obj(MakeShared<FJsonObject>()));
			return;
		}
		if (IgnoresKeys(PC))
		{
			Bridge.RespondError(Id, KeyIgnored, 409);
			return;
		}
		if (Mode == TEXT("hold"))
		{
			FHeldKey* Held = HeldKeys.Find(Key.GetFName());
			if (!Held)
			{
				Held = &HeldKeys.Add(Key.GetFName());
				Held->Key = Key;
				if (!bAxis)
				{
					SendKey(PC, Key, IE_Pressed);  // goes down once and stays down
				}
			}
			Held->Value = (float)Value;
			Held->bAxis = bAxis;
			Held->bRate = bRate;
			Held->Renewed = FPlatformTime::Seconds();
			// A timed hold ("seconds"): the game lets go after exactly that much game time, however late the brain is
			double Seconds = 0.0;
			const UWorld* World = Bridge.GetGameWorld();
			Held->Until = Args->TryGetNumberField(TEXT("seconds"), Seconds) && Seconds > 0.0 && World
				? World->GetTimeSeconds() + Seconds : 0.0;
			Bridge.Respond(Id, Obj(MakeShared<FJsonObject>()));
			return;
		}
		// A tap: an axis moves once; a key goes down, and up again a moment later, as a quick press does
		if (bAxis)
		{
			SendAxis(PC, Key, (float)Value, FApp::GetDeltaTime());
			Bridge.Respond(Id, Obj(MakeShared<FJsonObject>()));
			return;
		}
		const uint32 Tap = BeginTap(PC, Key);
		FPending Pending;
		Pending.Id = Id;
		Pending.Op = TEXT("key");
		Pending.StartReal = FPlatformTime::Seconds();
		Pending.Seconds = TapSeconds;
		Pending.Tick = [&Bridge, Key, Tap, StartFrame = GFrameCounter](FPending& P, double Now)
		{
			if (!TapDone(P, Now, StartFrame))
			{
				return false;
			}
			EndTap(Tap, !HeldKeys.Contains(Key.GetFName()));  // (unless it is held now)
			Bridge.Respond(P.Id, Obj(MakeShared<FJsonObject>()));
			return true;
		};
		Bridge.AddPending(MoveTemp(Pending));
	}

	void TickKeys(UPlaytestSubsystem& Bridge, float DeltaTime)
	{
		if (!Bridge.IsConnected())
		{
			ReleaseInputs(true);  // the brain is gone
		}
		UEnhancedInputLocalPlayerSubsystem* Played = HeldActions.Num() > 0 ? InputSubsystem(Bridge.GetGameWorld()) : nullptr;
		for (int32 I = HeldActions.Num() - 1; I >= 0; --I)
		{
			const UInputAction* Action = HeldActions[I].Action.Get();
			if (!Action || !Played || HeldActions[I].Subsystem.Get() != Played)
			{
				StopAction(HeldActions[I]);  // the session is gone
				HeldActions.RemoveAt(I);
				continue;
			}
#if UE_VERSION_OLDER_THAN(5, 3, 0)
			Played->InjectInputForAction(Action, HeldActions[I].Value, {}, {});
#endif
		}
		if (HeldKeys.Num() == 0)
		{
			return;
		}
		APlayerController* PC = PlayerController(Bridge.GetGameWorld());
		if (!Bridge.IsConnected() || !PC || PC != KeysController.Get() || IgnoresKeys(PC))
		{
			ReleaseHeldKeys(PC && PC == KeysController.Get() ? PC : nullptr);
			return;
		}
		const double Now = FPlatformTime::Seconds();
		const UWorld* World = Bridge.GetGameWorld();
		const double GameNow = World ? World->GetTimeSeconds() : 0.0;
		TArray<FName> Expired;
		for (TPair<FName, FHeldKey>& Pair : HeldKeys)
		{
			const FHeldKey& Held = Pair.Value;
			if (Held.Until > 0.0 ? GameNow >= Held.Until : Now - Held.Renewed > KeyLeaseSeconds)
			{
				Expired.Add(Pair.Key);
			}
			else if (Held.bAxis)
			{
				SendAxis(PC, Held.Key, Held.bRate ? Held.Value * DeltaTime : Held.Value, DeltaTime);
			}
		}
		for (const FName& Name : Expired)
		{
			const FHeldKey Held = HeldKeys.FindAndRemoveChecked(Name);
			if (!Held.bAxis)
			{
				SendKey(PC, Held.Key, IE_Released);
			}
		}
	}
}
