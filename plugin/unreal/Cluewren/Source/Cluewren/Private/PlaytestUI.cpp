// Modified by Crane Valley: widgets come from the class hash, not a walk of every object.
#include "PlaytestInternal.h"
#include "PlaytestJson.h"

#include "Blueprint/UserWidget.h"
#include "Blueprint/WidgetTree.h"
#include "Components/Button.h"
#include "Components/CheckBox.h"
#include "Components/ComboBoxString.h"
#include "Components/EditableText.h"
#include "Components/EditableTextBox.h"
#include "Components/Image.h"
#include "Components/Slider.h"
#include "Engine/GameViewportClient.h"
#include "Engine/World.h"
#include "Framework/Application/SlateApplication.h"
#include "Framework/Application/SlateUser.h"
#include "GenericPlatform/ICursor.h"
#include "Input/DragAndDrop.h"
#include "Input/Events.h"
#include "Input/HittestGrid.h"
#include "Input/Reply.h"
#include "InputCoreTypes.h"
#include "Layout/WidgetPath.h"
#include "Misc/App.h"
#include "Misc/CommandLine.h"
#include "Misc/Parse.h"
#include "Misc/ScopeExit.h"
#include "Slate/SObjectWidget.h"
#include "UObject/UObjectHash.h"
#include "Widgets/Input/SButton.h"
#include "Widgets/SViewport.h"
#include "Widgets/SWidget.h"
#include "Widgets/SWindow.h"

#if PLATFORM_WINDOWS
#include "Windows/AllowWindowsPlatformTypes.h"
#include "Windows/WindowsHWrapper.h"
#include "Windows/HideWindowsPlatformTypes.h"
#endif

namespace PlaytestUI
{
namespace
{
	/** An interactive element found at the last listing, to act on by its id. */
	struct FElement
	{
		FString Id;
		FString Kind;      // button, checkbox, combo, slider, text_input, widget
		FString Name;      // the UMG widget's name (e.g. BtnSinglePlayerMode)
		FString Owner;     // the user widget it belongs to (e.g. UI_MainMenu)
		FString Label;     // visible texts inside it
		bool bEnabled = true;
		TWeakObjectPtr<UWidget> Widget;
		TWeakPtr<SWidget> Slate;
		TWeakPtr<SObjectWidget> Handler;  // the nearest user widget that takes mouse and drag events
		TWeakObjectPtr<UButton> Button;   // a user widget's own single button (e.g. an inventory slot's): clicks go to it
		bool bButtonEnabled = false;
	};

	TArray<FElement> Last;

	FString ShortName(const UObject* Object)
	{
		FString Name = Object->GetName();
		const int32 Index = Name.Find(TEXT("_C_"), ESearchCase::CaseSensitive, ESearchDir::FromEnd);
		return Index != INDEX_NONE ? Name.Left(Index) : Name;
	}

	/** Whether a user widget's class (a Blueprint) handles the mouse or drag and drop itself: then it is
	 *  something to click or drag, like an inventory slot, even without a button in it. */
	bool HandlesInput(const UUserWidget* User)
	{
		static const FName Handlers[] = {
			TEXT("OnMouseButtonDown"), TEXT("OnMouseButtonUp"), TEXT("OnMouseButtonDoubleClick"),
			TEXT("OnDragDetected"), TEXT("OnDrop"), TEXT("OnPreviewMouseButtonDown"),
		};
		const UClass* Class = User->GetClass();
		for (const FName& Name : Handlers)
		{
			const UFunction* Function = Class->FindFunctionByName(Name);
			if (Function && Function->GetOuterUClass() != UUserWidget::StaticClass())
			{
				return true;
			}
		}
		return false;
	}

	/** The visible texts in a widget, then the names of the images in it (an icon says what an item slot
	 *  holds when no text does, e.g. [T_Icon_Stone]). */
	void Texts(const TSharedRef<SWidget>& Widget, TArray<FString>& Out, const TMap<const SWidget*, UWidget*>& Native,
		TArray<FString>& Icons, int32 Depth = 0)
	{
		if (Depth > 32 || Out.Num() >= 4 || !Widget->GetVisibility().IsVisible())
		{
			return;
		}
		if (UWidget* const* W = Native.Find(&Widget.Get()))
		{
			if (const UImage* Image = Cast<UImage>(*W))
			{
				const UObject* Resource = Image->GetBrush().GetResourceObject();
				const FString Name = Resource ? Resource->GetName() : FString();
				if (!Name.IsEmpty() && Icons.Num() < 2 && !Icons.Contains(Name))
				{
					Icons.Add(Name);
				}
			}
		}
		const FString Text = PlaytestScreen::TextOf(Widget).TrimStartAndEnd();
		if (!Text.IsEmpty() && !Out.Contains(Text))
		{
			Out.Add(Text.Left(60));
		}
		if (FChildren* Children = Widget->GetChildren())
		{
			for (int32 i = 0; i < Children->Num(); ++i)
			{
				Texts(Children->GetChildAt(i), Out, Native, Icons, Depth + 1);
			}
		}
	}

	struct FLister
	{
		TMap<const SWidget*, UWidget*> Native;  // Slate widget -> the UMG widget that made it
		TArray<FElement> Out;
		TSet<FString> Ids;

		FString UniqueId(const FString& Base)
		{
			FString Id = Base;
			for (int32 i = 2; Ids.Contains(Id); ++i)
			{
				Id = FString::Printf(TEXT("%s#%d"), *Base, i);
			}
			Ids.Add(Id);
			return Id;
		}

		void Add(const TSharedRef<SWidget>& Slate, UWidget* Widget, const FString& Kind, const FString& Owner,
			const TSharedPtr<SObjectWidget>& Handler, bool bReached)
		{
			FElement E;
			E.Kind = Kind;
			E.Name = Widget ? ShortName(Widget) : Slate->GetTypeAsString();
			E.Owner = Owner;
			E.Id = UniqueId(Owner.IsEmpty() || Owner == E.Name ? E.Name : Owner + TEXT(".") + E.Name);
			TArray<FString> Found, Icons;
			Texts(Slate, Found, Native, Icons);
			for (const FString& Icon : Icons)
			{
				Found.Add(FString::Printf(TEXT("[%s]"), *Icon));
			}
			E.Label = FString::Join(Found, TEXT(" / "));
			E.bEnabled = bReached && (!Widget || Widget->GetIsEnabled());
			E.Widget = Widget;
			E.Slate = Slate;
			E.Handler = Handler;
			Out.Add(MoveTemp(E));
		}

		/** A button directly inside a user widget that is itself an element (e.g. an inventory slot) is that
		 *  element's button rather than an element of its own: one entry per slot, clicked through its button,
		 *  right-clicked and dragged through the widget. */
		bool Merge(UWidget* W, const FString& Owner, const TSharedPtr<SObjectWidget>& Handler, bool bReached)
		{
			UButton* Button = Cast<UButton>(W);
			if (!Button || !Handler.IsValid())
			{
				return false;
			}
			for (int32 i = Out.Num() - 1; i >= 0; --i)
			{
				FElement& E = Out[i];
				if (E.Slate.Pin() == StaticCastSharedPtr<SWidget>(Handler))
				{
					if (E.Button.IsValid() || !E.Widget.IsValid() || Owner != ShortName(E.Widget.Get()))
					{
						return false;
					}
					E.Button = Button;
					E.bButtonEnabled = bReached && Button->GetIsEnabled();
					return true;
				}
			}
			return false;
		}

		void Walk(const TSharedRef<SWidget>& Widget, const FString& Owner, const TSharedPtr<SObjectWidget>& Handler, bool bReached,
			int32 Depth)
		{
			if (Depth > 96 || !Widget->GetVisibility().IsVisible() || Widget->GetRenderOpacity() <= 0.f)
			{
				return;
			}
			bReached = bReached && Widget->IsEnabled() && Widget->GetVisibility().AreChildrenHitTestVisible();
			static const FName ObjectWidgetType(TEXT("SObjectWidget"));
			FString NextOwner = Owner;
			TSharedPtr<SObjectWidget> NextHandler = Handler;
			if (Widget->GetType() == ObjectWidgetType)
			{
				TSharedRef<SObjectWidget> Object = StaticCastSharedRef<SObjectWidget>(Widget);
				if (UUserWidget* User = Object->GetWidgetObject())
				{
					if (HandlesInput(User))
					{
						Add(Widget, User, TEXT("widget"), Owner, Object, bReached);
						NextHandler = Object;
					}
					NextOwner = ShortName(User);
				}
			}
			else if (UWidget** Found = Native.Find(&Widget.Get()))
			{
				UWidget* W = *Found;
				const TCHAR* Kind =
					W->IsA<UButton>() ? TEXT("button") :
					W->IsA<UCheckBox>() ? TEXT("checkbox") :
					W->IsA<UComboBoxString>() ? TEXT("combo") :
					W->IsA<USlider>() ? TEXT("slider") :
					(W->IsA<UEditableTextBox>() || W->IsA<UEditableText>()) ? TEXT("text_input") : nullptr;
				const bool bHit = bReached && Widget->GetVisibility().IsHitTestVisible();
				if (Kind && Merge(W, Owner, Handler, bHit))
				{
					Kind = nullptr;  // the button is its user widget's own: clicking the widget clicks it
				}
				if (Kind)
				{
					Add(Widget, W, Kind, Owner, Handler, bHit);
				}
			}
			if (FChildren* Children = Widget->GetChildren())
			{
				for (int32 i = 0; i < Children->Num(); ++i)
				{
					Walk(Children->GetChildAt(i), NextOwner, NextHandler, bReached, Depth + 1);
				}
			}
		}
	};

	FPointerEvent Pointer(const FGeometry& Geometry, const FKey& Button, bool bDown)
	{
		// Before 5.8 an event keeps a pointer to the pressed buttons it is given, and handlers may keep a copy of it.
		static const FTouchKeySet Right(EKeys::RightMouseButton);
		const FVector2D At = Geometry.GetAbsolutePositionAtCoordinates(FVector2D(0.5, 0.5));
		const TSet<FKey>& Pressed = !bDown ? FTouchKeySet::EmptySet : Button == EKeys::RightMouseButton ? Right : FTouchKeySet::StandardSet;
		return FPointerEvent(0, At, At, Pressed, Button, 0.f, FModifierKeysState());
	}

	/** The element as the screen is now: listed afresh, so an element that was hidden or disabled since
	 *  (e.g. a "+" button that disappears when no points are left) can't be acted on, as for a player. */
	const FElement* Find(UWorld* World, const FString& Id)
	{
		List(World);
		for (const FElement& E : Last)
		{
			if (E.Id == Id && E.Slate.IsValid())
			{
				return &E;
			}
		}
		return nullptr;
	}

	/** Mouse events straight to the widget (and the user widget handling them): headless games paint
	 *  nothing, so Slate can't route a pointer by position, but widgets take the events all the same. */
	void Mouse(const FElement& E, const FKey& Button, bool bDouble)
	{
		TSharedPtr<SWidget> Target = E.Handler.IsValid() && E.Kind != TEXT("button") ? TSharedPtr<SWidget>(E.Handler.Pin()) : E.Slate.Pin();
		if (!Target.IsValid())
		{
			return;
		}
		const FGeometry Geometry = Target->GetCachedGeometry();
		if (bDouble)
		{
			Target->OnMouseButtonDoubleClick(Geometry, Pointer(Geometry, Button, true));
		}
		else
		{
			Target->OnMouseButtonDown(Geometry, Pointer(Geometry, Button, true));
		}
		Target->OnMouseButtonUp(Geometry, Pointer(Geometry, Button, false));
	}

	bool Renders()
	{
		static const bool bRenders = FApp::CanEverRender() && !FParse::Param(FCommandLine::Get(), TEXT("nullrhi"));
		return bRenders;
	}

	FVector2D MiddleOf(const SWidget& Widget)
	{
		return FVector2D(Widget.GetCachedGeometry().GetAbsolutePositionAtCoordinates(FVector2f(0.5f, 0.5f)));
	}

	bool Holds(const FWidgetPath& Path, const SWidget* Widget)
	{
		return Widget && Path.ContainsWidget(Widget);
	}

	bool Contains(const FSlateRect& Rect, const FVector2D& At)
	{
		return At.X >= Rect.Left && At.X <= Rect.Right && At.Y >= Rect.Top && At.Y <= Rect.Bottom;
	}

	/** What a press there lands on, named by its user widget when it is in one. */
	FString InFront(const FWidgetPath& Path)
	{
		if (!Path.IsValid())
		{
			return TEXT("nothing");
		}
		static const FName ObjectWidgetType(TEXT("SObjectWidget"));
		for (int32 i = Path.Widgets.Num() - 1; i >= 0; --i)
		{
			const TSharedRef<SWidget>& Widget = Path.Widgets[i].Widget;
			if (Widget->GetType() == ObjectWidgetType)
			{
				if (const UUserWidget* User = StaticCastSharedRef<SObjectWidget>(Widget)->GetWidgetObject())
				{
					return ShortName(User);
				}
			}
		}
		return Path.GetLastWidget()->GetTypeAsString();
	}

	/** The deepest UMG button in the path: the press goes to it unless a widget that holds it takes the press first. */
	const UButton* ButtonIn(UWorld* World, const FWidgetPath& Path)
	{
		TArray<UObject*> Buttons;
		GetObjectsOfClass(UButton::StaticClass(), Buttons);
		const UButton* Deepest = nullptr;
		int32 Depth = INDEX_NONE;
		for (UObject* Object : Buttons)
		{
			const UButton* Button = Cast<UButton>(Object);
			const TSharedPtr<SWidget> Cached = IsValid(Button) && Button->GetWorld() == World ? Button->GetCachedWidget() : nullptr;
			if (!Cached.IsValid())
			{
				continue;
			}
			for (int32 At = Path.Widgets.Num() - 1; At > Depth; --At)
			{
				if (&Path.Widgets[At].Widget.Get() == Cached.Get())
				{
					Depth = At;
					Deepest = Button;
					break;
				}
			}
		}
		return Deepest;
	}

#if PLATFORM_WINDOWS
	bool CursorClipped(RECT& Clip)
	{
		::GetClipCursor(&Clip);
		const LONG Left = ::GetSystemMetrics(SM_XVIRTUALSCREEN);
		const LONG Top = ::GetSystemMetrics(SM_YVIRTUALSCREEN);
		return Clip.left > Left || Clip.top > Top || Clip.right < Left + ::GetSystemMetrics(SM_CXVIRTUALSCREEN)
			|| Clip.bottom < Top + ::GetSystemMetrics(SM_CYVIRTUALSCREEN);
	}
#endif

	/**
	 * A drag as the mouse makes one, routed by Slate itself in the game's window: over the source's middle, a press, a
	 * move past the drag distance, a move to the target's middle and a release there. Slate hit-tests each point,
	 * routes the press, detects the drag, sends enter, leave, over and the drop up the widget path and tells the
	 * operation. The events are the user's mouse pointer's, but the user's cursor is not moved. All of it happens within
	 * one frame, as a fast mouse's events can: Slate's synthesized moves from the user's real cursor, made every frame,
	 * can't come between the press and the release. Whatever the drag leaves held (a capture, a cursor lock or
	 * high-precision mode a reply asked for, the pointer's position) is let go on every way out.
	 */
	FString DragRouted(UWorld* World, const FElement& From, const FElement& To)
	{
		FSlateApplication& Slate = FSlateApplication::Get();
		UGameViewportClient* Client = World ? World->GetGameViewport() : nullptr;
		const TSharedPtr<SViewport> Viewport = Client ? Client->GetGameViewportWidget() : nullptr;
		const TSharedPtr<SWindow> Window = Viewport.IsValid() ? Slate.FindWidgetWindow(Viewport.ToSharedRef()) : nullptr;
		const TSharedPtr<FSlateUser> User = Slate.GetCursorUser();
		const TSharedPtr<GenericApplication> Platform = Slate.GetPlatformApplication();
		if (!Window.IsValid() || !User.IsValid() || !Platform.IsValid())
		{
			return TEXT("drag: the game has no window to drag in");
		}
		const int32 UserIndex = User->GetUserIndex();
		const uint32 Index = FSlateApplication::CursorPointerIndex;
		// Slate gives input only to the top modal window and its children.
		const TSharedPtr<SWindow> Modal = Slate.GetActiveModalWindow();
		bool bUnderModal = Modal.IsValid();
		for (TSharedPtr<SWindow> Up = Window; Up.IsValid() && bUnderModal; Up = Up->GetParentWindow())
		{
			bUnderModal = Up != Modal;
		}
		if (bUnderModal)
		{
			return FString::Printf(TEXT("drag: a modal window is open (%s): the game's window takes no mouse input"), *Modal->GetTitle().ToString());
		}
		if (Slate.GetPressedMouseButtons().Num() > 0)
		{
			return TEXT("drag: a mouse button is held down on this computer");
		}
		if (User->IsDragDropping())
		{
			return TEXT("drag: another drag is in progress");
		}
		// ProcessMouseButtonDownEvent gives a press to the captor; RoutePointerDownEvent doesn't, so it would reach a
		// widget the mouse can't.
		if (User->HasCapture(Index))
		{
			return FString::Printf(TEXT("the mouse is captured by %s: a press goes there, not to %s"), *InFront(User->GetCaptorPath(Index)), *From.Id);
		}
		// The Route functions rescale positions there again, and the drag detection compares positions of both kinds.
		if (!GIsEditor && Slate.GetTransformFullscreenMouseInput() && Window->GetWindowMode() == EWindowMode::Fullscreen)
		{
			return TEXT("drag: the game is in exclusive fullscreen, where Slate rescales pointer positions: drag in a window or borderless");
		}
		// In the game's own window: Slate's own lookup asks first for the window under the user's real cursor. This is
		// LocateWidgetInWindow's, which is protected; its fullscreen remap is refused above.
		auto Under = [&Slate, &Window, UserIndex](const FVector2D& At)
		{
			if (!Window->IsVisible() || !Window->AcceptsInput() || !Window->IsScreenspaceMouseWithin(At))
			{
				return FWidgetPath();
			}
			TArray<FWidgetAndPointer> Hit = Window->GetHittestGrid().GetBubblePath(At, Slate.GetCursorRadius(), false, UserIndex);
			return FWidgetPath(Hit);
		};
		const FSlateRect Inside = Window->GetClientRectInScreen().InsetBy(FMargin(2.f));
		FVector2D Start, End;
		{
			// Not held past the checks: a widget the game removes during the drag must drop out of Slate's paths.
			const TSharedPtr<SWidget> Source = From.Slate.Pin();
			const TSharedPtr<SWidget> Target = To.Slate.Pin();
			if (!Source.IsValid() || !Target.IsValid())
			{
				return FString::Printf(TEXT("no element %s on screen"), *(Source.IsValid() ? To.Id : From.Id));
			}
			Start = MiddleOf(*Source);
			End = MiddleOf(*Target);
			const FWidgetPath AtStart = Under(Start);
			if (!Holds(AtStart, Source.Get()))
			{
				return FString::Printf(TEXT("%s is not under its own middle: %s is"), *From.Id, *InFront(AtStart));
			}
			const FWidgetPath AtEnd = Under(End);
			if (!Holds(AtEnd, Target.Get()))
			{
				return FString::Printf(TEXT("%s is not under its own middle: %s is"), *To.Id, *InFront(AtEnd));
			}
			// Such a button acts on the press (or, PreciseClick, on a release over it) and never starts a drag.
			if (const UButton* Button = ButtonIn(World, AtStart))
			{
				const EButtonClickMethod::Type Method = Button->GetClickMethod();
				if (Method == EButtonClickMethod::MouseDown || Method == EButtonClickMethod::PreciseClick)
				{
					return FString::Printf(TEXT("%s can't be dragged: a press on the button under its middle clicks it"), *From.Id);
				}
			}
		}
		FVector2D Toward = End - Start;
		Toward = Toward.IsNearlyZero() ? FVector2D(1.0, 0.0) : Toward.GetSafeNormal();
		const FVector2D Ways[] = { Toward, -Toward, FVector2D(Toward.Y, -Toward.X), FVector2D(-Toward.Y, Toward.X) };
		// ProcessReply starts a drag only with widgets under the pointer, so the move past the drag distance stays inside.
		FVector2D Past = Start;
		for (const FVector2D& Way : Ways)
		{
			Past = Start + Way * (Slate.GetDragTriggerDistance() + 1.0);
			if (Contains(Inside, Past))
			{
				break;
			}
		}
		if (!Contains(Inside, Past))
		{
			return FString::Printf(TEXT("drag: no room in the game's window to move past the drag distance from %s's middle"), *From.Id);
		}

		// Before 5.8 an event keeps a pointer to the pressed buttons it is given.
		const TSet<FKey>& Held = FTouchKeySet::StandardSet;
		const TSet<FKey>& Free = FTouchKeySet::EmptySet;
		auto Event = [UserIndex, Index](const FVector2D& At, const FVector2D& Was, const TSet<FKey>& Pressed, const FKey& Button)
		{
			return FPointerEvent(UserIndex, Index, At, Was, Pressed, Button, 0.f, FModifierKeysState());
		};
		const TWeakObjectPtr<UWorld> Played(World);
		const TWeakPtr<SViewport> Shown(Viewport);
		auto Alive = [&Slate, &Played, &Shown, &Window]()
		{
			const UWorld* Now = Played.Get();
			UGameViewportClient* NowClient = Now && !Now->bIsTearingDown ? Now->GetGameViewport() : nullptr;
			const TSharedPtr<SViewport> NowViewport = NowClient ? NowClient->GetGameViewportWidget() : nullptr;
			return NowViewport.IsValid() && NowViewport == Shown.Pin() && Slate.FindWidgetWindow(NowViewport.ToSharedRef()) == Window;
		};
		const TSharedPtr<ICursor> Cursor = Slate.GetPlatformCursor();
		const FVector2D CursorWas = Cursor.IsValid() ? Cursor->GetPosition() : FVector2D::ZeroVector;
		const FVector2D PointerWas = User->GetCursorPosition();
		const bool bPreciseWas = Platform->IsUsingHighPrecisionMouseMode();
#if PLATFORM_WINDOWS
		RECT ClipWas;
		const bool bClippedWas = CursorClipped(ClipWas);
#endif

		// ProcessMouseButtonDownEvent switches to the widgets' world (PIE) around a press, and CancelDragDrop doesn't
		// switch at all: everything here runs in the game's world.
		FScopedSwitchWorldHack SwitchWorld(Window);
		ON_SCOPE_EXIT
		{
			if (User->IsDragDropping())
			{
				User->CancelDragDrop();
			}
			if (User->HasCapture(Index))
			{
				User->ReleaseCapture(Index);
			}
			if (!bPreciseWas && Platform->IsUsingHighPrecisionMouseMode())
			{
				Platform->SetHighPrecisionMouseMode(false, Window->GetNativeWindow());
				Platform->SetCapture(nullptr);
			}
#if PLATFORM_WINDOWS
			RECT Clip;
			CursorClipped(Clip);
			if (Clip.left != ClipWas.left || Clip.top != ClipWas.top || Clip.right != ClipWas.right || Clip.bottom != ClipWas.bottom)
			{
				// FSlateUser::UnlockCursor is Slate's own, and a reply asking for it is the public way there; it would also
				// drop a lock the game held before, which only the OS clip is put back for.
				if (!bClippedWas)
				{
					Slate.ProcessReply(FWidgetPath(), FReply::Handled().ReleaseMouseLock(), nullptr, nullptr, UserIndex);
				}
				::ClipCursor(bClippedWas ? &ClipWas : nullptr);
			}
#endif
			if (Cursor.IsValid() && Cursor->GetPosition() != CursorWas)
			{
				Cursor->SetPosition(FMath::RoundToInt(CursorWas.X), FMath::RoundToInt(CursorWas.Y));
			}
			// Slate's own synthesized move at the user's pointer: hover goes back to it, and the next move starts from
			// there, with no jump from the drag's last point.
			Slate.ProcessMouseMoveEvent(Event(PointerWas, PointerWas, Free, EKeys::Invalid), true);
		};
		const FString Stopped = TEXT("drag: the game stopped or its window closed during the drag");

		// A press nothing dragged is let go with no widget but the one pressed acting on it: a release over another one
		// could click it (a button that clicks on release does without a press). The captor loses the capture first, and
		// a captured SButton lets go of its press then without clicking (OnMouseCaptureLost); a widget that took the press
		// without capturing has no pressed state of the engine's (SObjectWidget only forwards the press). The release
		// itself goes to the game's window alone, whose OnMouseButtonUp does nothing without a capture: Slate ends the
		// press there, a drag detection the press armed included. When the game itself took the press (its viewport),
		// it gets the release there, as from the mouse, or its button would stay down.
		auto LetGo = [&](const FVector2D& At, const TSharedPtr<SWidget>& Pressed)
		{
			if (!Alive() || !Window->IsVisible() || !Window->IsScreenspaceMouseWithin(At))
			{
				return false;
			}
			// Cut from the hit test itself: FWidgetPath::GetPathDownTo keeps only Visible widgets, and a path's root (a
			// window) or the user widgets in it can be hit-test invisible.
			TArray<FWidgetAndPointer> Hit = Window->GetHittestGrid().GetBubblePath(At, Slate.GetCursorRadius(), false, UserIndex);
			if (Hit.Num() == 0)
			{
				return false;
			}
			const TSharedPtr<SViewport> Game = Shown.Pin();
			const int32 GameAt = Game.IsValid() && Pressed == StaticCastSharedPtr<SWidget>(Game)
				? Hit.IndexOfByPredicate([&Game](const FWidgetAndPointer& One) { return &One.Widget.Get() == Game.Get(); })
				: INDEX_NONE;
			if (GameAt != INDEX_NONE)
			{
				Slate.RoutePointerUpEvent(FWidgetPath(MakeArrayView(Hit.GetData(), GameAt + 1)), Event(At, At, Free, EKeys::LeftMouseButton));
				return true;
			}
			if (User->HasCapture(Index))
			{
				User->ReleaseCapture(Index);
			}
			Slate.RoutePointerUpEvent(FWidgetPath(MakeArrayView(Hit.GetData(), 1)), Event(At, At, Free, EKeys::LeftMouseButton));
			return false;
		};
		auto CantDrag = [&](const FVector2D& At, const TSharedPtr<SWidget>& Pressed)
		{
			return LetGo(At, Pressed)
				? FString::Printf(TEXT("%s can't be dragged: the game under its middle took the press, and the release"), *From.Id)
				: FString::Printf(TEXT("%s can't be dragged"), *From.Id);
		};

		Slate.RoutePointerMoveEvent(Under(Start), Event(Start, Start, Free, EKeys::Invalid), false);
		if (!Alive())
		{
			return Stopped;
		}
		const FWidgetPath AtStart = Under(Start);
		if (!Holds(AtStart, From.Slate.Pin().Get()))
		{
			return FString::Printf(TEXT("%s left the screen when the pointer came over it: %s is under its middle"), *From.Id, *InFront(AtStart));
		}
		const FReply Press = Slate.RoutePointerDownEvent(AtStart, Event(Start, Start, Held, EKeys::LeftMouseButton));
		const TWeakPtr<SWidget> Pressed = Press.IsEventHandled() ? Press.GetHandler() : nullptr;
		if (!Alive())
		{
			return Stopped;
		}
		if (!Holds(Under(Start), From.Slate.Pin().Get()))
		{
			LetGo(Start, Pressed.Pin());
			return FString::Printf(TEXT("%s left the screen when pressed"), *From.Id);
		}
		if (!Press.GetDetectDragRequest().IsValid())
		{
			return CantDrag(Start, Pressed.Pin());
		}
		Slate.RoutePointerMoveEvent(Under(Past), Event(Past, Start, Held, EKeys::Invalid), false);
		if (!Alive())
		{
			return Stopped;
		}
		if (!User->IsDragDropping())
		{
			return CantDrag(Past, Pressed.Pin());
		}
		Slate.RoutePointerMoveEvent(Under(End), Event(End, Past, Held, EKeys::Invalid), false);
		if (!Alive())
		{
			return Stopped;
		}
		// A canceled drag ends without a release: one over the target could click a button there that acts on release.
		if (!User->IsDragDropping())
		{
			return FString::Printf(TEXT("the drag from %s was canceled before it reached %s"), *From.Id, *To.Id);
		}
		const FWidgetPath AtEnd = Under(End);
		if (!Holds(AtEnd, To.Slate.Pin().Get()))
		{
			return FString::Printf(TEXT("%s left the screen during the drag, or another widget came over it"), *To.Id);
		}
		// To a captor the release goes instead, and the drop is never routed.
		const bool bCaptured = User->HasCapture(Index);
		const bool bTaken = Slate.RoutePointerUpEvent(AtEnd, Event(End, End, Free, EKeys::LeftMouseButton)).IsEventHandled() && !bCaptured;
		return bTaken ? FString() : FString::Printf(TEXT("%s didn't take the drop"), *To.Id);
	}

}

TArray<TSharedPtr<FJsonValue>> List(UWorld* World)
{
	FLister Lister;
	UGameViewportClient* Viewport = World ? World->GetGameViewport() : nullptr;
	TSharedPtr<SViewport> Root = Viewport ? Viewport->GetGameViewportWidget() : nullptr;
	TArray<TSharedPtr<FJsonValue>> Out;
	if (!Root.IsValid())
	{
		Last.Reset();
		return Out;
	}
	TArray<UObject*> Widgets;
	GetObjectsOfClass(UUserWidget::StaticClass(), Widgets);
	for (UObject* Object : Widgets)
	{
		UUserWidget* User = Cast<UUserWidget>(Object);
		if (!IsValid(User) || User->GetWorld() != World || !User->WidgetTree)
		{
			continue;
		}
		User->WidgetTree->ForEachWidget([&Lister](UWidget* Child)
		{
			if (TSharedPtr<SWidget> Cached = Child ? Child->GetCachedWidget() : nullptr)
			{
				Lister.Native.Add(Cached.Get(), Child);
			}
		});
	}
	Lister.Walk(Root.ToSharedRef(), FString(), nullptr, true, 0);
	Last = Lister.Out;
	for (const FElement& E : Last)
	{
		TSharedRef<FJsonObject> Item = MakeShared<FJsonObject>();
		Item->SetStringField(TEXT("id"), E.Id);
		Item->SetStringField(TEXT("kind"), E.Kind);
		Item->SetStringField(TEXT("name"), E.Name);
		Item->SetStringField(TEXT("owner"), E.Owner);
		Item->SetStringField(TEXT("label"), E.Label);
		Item->SetBoolField(TEXT("enabled"), E.bEnabled);
		UWidget* W = E.Widget.Get();
		if (const UCheckBox* Check = Cast<UCheckBox>(W))
		{
			Item->SetBoolField(TEXT("checked"), Check->IsChecked());
		}
		else if (const UComboBoxString* Combo = Cast<UComboBoxString>(W))
		{
			Item->SetStringField(TEXT("selected"), Combo->GetSelectedOption());
			TArray<TSharedPtr<FJsonValue>> Options;
			for (int32 i = 0; i < Combo->GetOptionCount() && i < 20; ++i)
			{
				Options.Add(MakeShared<FJsonValueString>(Combo->GetOptionAtIndex(i)));
			}
			Item->SetArrayField(TEXT("options"), Options);
		}
		else if (const USlider* Slider = Cast<USlider>(W))
		{
			Item->SetNumberField(TEXT("value"), Slider->GetValue());
		}
		else if (const UEditableTextBox* Box = Cast<UEditableTextBox>(W); Box && !Box->GetIsPassword())
		{
			Item->SetStringField(TEXT("text"), Box->GetText().ToString());
		}
		else if (const UEditableText* Field = Cast<UEditableText>(W); Field && !Field->GetIsPassword())
		{
			Item->SetStringField(TEXT("text"), Field->GetText().ToString());
		}
		Out.Add(MakeShared<FJsonValueObject>(Item));
	}
	return Out;
}

FString Act(UWorld* World, const TSharedPtr<FJsonObject>& Args, FJsonObject* Answer)
{
	FString Id, Action = TEXT("click");
	Args->TryGetStringField(TEXT("id"), Id);
	Args->TryGetStringField(TEXT("action"), Action);
	const FElement* Found = Find(World, Id);
	if (!Found)
	{
		return FString::Printf(TEXT("no element %s on screen"), *Id);
	}
	const FElement E = *Found;  // a listing below may replace Last
	if (!E.bEnabled)
	{
		return FString::Printf(TEXT("%s is disabled"), *Id);
	}
	UWidget* W = E.Widget.Get();
	if (Action == TEXT("click"))
	{
		UButton* Own = E.bButtonEnabled ? E.Button.Get() : nullptr;
		if (UButton* Button = Own ? Own : Cast<UButton>(W))
		{
			// As a real click: pressed, released, clicked
			Button->OnPressed.Broadcast();
			Button->OnReleased.Broadcast();
			TSharedPtr<SWidget> Slate = Own ? Own->GetCachedWidget() : E.Slate.Pin();
			if (Slate.IsValid() && Slate->GetType() == FName(TEXT("SButton")))
			{
				StaticCastSharedPtr<SButton>(Slate)->SimulateClick();
			}
			else
			{
				Button->OnClicked.Broadcast();
			}
		}
		else if (UCheckBox* Check = Cast<UCheckBox>(W))
		{
			const bool bChecked = !Check->IsChecked();
			Check->SetIsChecked(bChecked);
			Check->OnCheckStateChanged.Broadcast(bChecked);
		}
		else if (UComboBoxString* Combo = Cast<UComboBoxString>(W))
		{
			FString Option;
			if (!Args->TryGetStringField(TEXT("option"), Option))
			{
				if (Combo->GetOptionCount() > 0)
				{
					Option = Combo->GetOptionAtIndex((Combo->GetSelectedIndex() + 1) % Combo->GetOptionCount());
				}
			}
			else if (Combo->FindOptionIndex(Option) == INDEX_NONE)
			{
				return FString::Printf(TEXT("%s has no option %s"), *Id, *Option);
			}
			Combo->SetSelectedOption(Option);
		}
		else
		{
			Mouse(E, EKeys::LeftMouseButton, false);
		}
	}
	else if (Action == TEXT("right_click"))
	{
		Mouse(E, EKeys::RightMouseButton, false);
	}
	else if (Action == TEXT("double_click"))
	{
		Mouse(E, EKeys::LeftMouseButton, true);
	}
	else if (Action == TEXT("set"))
	{
		// GetNumberField and GetStringField log a LogJson error for a value of another kind, and before 5.6 for one not
		// given, which the log capture reports as the game's.
		const auto FirstOf = [&Args](std::initializer_list<const TCHAR*> Fields)
		{
			for (const TCHAR* Field : Fields)
			{
				const TSharedPtr<FJsonValue> Json = Args->TryGetField(Field);
				if (Json.IsValid() && !Json->IsNull())
				{
					return Json;
				}
			}
			return TSharedPtr<FJsonValue>();
		};
		const TSharedPtr<FJsonValue> GivenValue = FirstOf({ TEXT("value") });
		FString Typed;
		const bool bTyped = PlaytestJson::TextOf(FirstOf({ TEXT("text"), TEXT("value") }), Typed);
		if (USlider* Slider = Cast<USlider>(W))
		{
			double Number = 0.0;
			if (!GivenValue.IsValid() || !GivenValue->TryGetNumber(Number))
			{
				return FString::Printf(TEXT("%s takes value, a number"), *Id);
			}
			const float Asked = (float)Number;
			const float Value = FMath::Clamp(Asked, Slider->GetMinValue(), Slider->GetMaxValue());
			Slider->SetValue(Value);
			if (Answer && Value != Asked)
			{
				Answer->SetField(TEXT("value"), PlaytestJson::Number(Value, true));
				Answer->SetStringField(TEXT("note"), FString::Printf(TEXT("%s goes from %s to %s: set to %s, not %s"), *Id,
					*FString::SanitizeFloat(Slider->GetMinValue()), *FString::SanitizeFloat(Slider->GetMaxValue()),
					*FString::SanitizeFloat(Value), *FString::SanitizeFloat(Asked)));
			}
		}
		else if (UCheckBox* Check = Cast<UCheckBox>(W))
		{
			FString Flag;
			PlaytestJson::TextOf(GivenValue, Flag);
			const bool bChecked = Flag == TEXT("true") || Flag == TEXT("1");
			if (!bChecked && Flag != TEXT("false") && Flag != TEXT("0"))
			{
				return FString::Printf(TEXT("%s takes value, true or false"), *Id);
			}
			if (Check->IsChecked() != bChecked)
			{
				Check->SetIsChecked(bChecked);
				Check->OnCheckStateChanged.Broadcast(bChecked);
			}
		}
		else if (UComboBoxString* Combo = Cast<UComboBoxString>(W))
		{
			FString Option;
			if (!PlaytestJson::TextOf(FirstOf({ TEXT("option"), TEXT("text"), TEXT("value") }), Option))
			{
				return FString::Printf(TEXT("%s takes option, text or value"), *Id);
			}
			if (Combo->FindOptionIndex(Option) == INDEX_NONE)
			{
				return FString::Printf(TEXT("%s has no option %s"), *Id, *Option);
			}
			Combo->SetSelectedOption(Option);
		}
		else if (!bTyped && (W->IsA<UEditableTextBox>() || W->IsA<UEditableText>()))
		{
			return FString::Printf(TEXT("%s takes text or value"), *Id);
		}
		else if (UEditableTextBox* Box = Cast<UEditableTextBox>(W))
		{
			const FText Text = FText::FromString(Typed);
			Box->SetText(Text);
			Box->OnTextChanged.Broadcast(Text);
			Box->OnTextCommitted.Broadcast(Text, ETextCommit::OnEnter);
		}
		else if (UEditableText* Edit = Cast<UEditableText>(W))
		{
			const FText Text = FText::FromString(Typed);
			Edit->SetText(Text);
			Edit->OnTextChanged.Broadcast(Text);
			Edit->OnTextCommitted.Broadcast(Text, ETextCommit::OnEnter);
		}
		else
		{
			return FString::Printf(TEXT("%s takes no value"), *Id);
		}
	}
	else if (Action == TEXT("drag"))
	{
		FString ToId;
		Args->TryGetStringField(TEXT("to"), ToId);
		const FElement* ToFound = Find(World, ToId);
		if (!ToFound)
		{
			return FString::Printf(TEXT("no element %s on screen to drop on"), *ToId);
		}
		const FElement To = *ToFound;
		if (Renders())
		{
			return DragRouted(World, E, To);
		}
		// Headless, nothing is painted for Slate to hit-test: the handlers are called directly.
		TSharedPtr<SObjectWidget> Source = E.Handler.Pin();
		TSharedPtr<SObjectWidget> Target = To.Handler.Pin();
		if (!Source.IsValid() || !Target.IsValid())
		{
			return TEXT("drag and drop needs widgets that handle it on both ends");
		}
		// As Slate does it: press on the source, a drag is detected, then enter, over and drop on the target
		const FGeometry From = Source->GetCachedGeometry();
		Source->OnMouseButtonDown(From, Pointer(From, EKeys::LeftMouseButton, true));
		const FReply Reply = Source->OnDragDetected(From, Pointer(From, EKeys::LeftMouseButton, true));
		TSharedPtr<FDragDropOperation> Operation = Reply.GetDragDropContent();
		if (!Operation.IsValid())
		{
			Source->OnMouseButtonUp(From, Pointer(From, EKeys::LeftMouseButton, false));
			return FString::Printf(TEXT("%s can't be dragged"), *Id);
		}
		const FGeometry Onto = Target->GetCachedGeometry();
		const FDragDropEvent Event(Pointer(Onto, EKeys::LeftMouseButton, false), Operation);
		Target->OnDragEnter(Onto, Event);
		Target->OnDragOver(Onto, Event);
		const bool bHandled = Target->OnDrop(Onto, Event).IsEventHandled();
		Operation->OnDrop(bHandled, Pointer(Onto, EKeys::LeftMouseButton, false));
		if (!bHandled)
		{
			return FString::Printf(TEXT("%s didn't take the drop"), *ToId);
		}
	}
	else
	{
		return FString::Printf(TEXT("unknown action %s"), *Action);
	}
	return FString();
}
}
