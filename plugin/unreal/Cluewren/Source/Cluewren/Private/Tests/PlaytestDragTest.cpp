// A ui_act drag in a game Slate paints, in Play In Editor: Automation RunTests Cluewren.Rendered. The widgets come from
// the test project eng/test-plugins.ps1 -Rendered makes.
#include "Misc/AutomationTest.h"

#if WITH_DEV_AUTOMATION_TESTS && WITH_EDITOR

#include "Blueprint/UserWidget.h"
#include "Blueprint/WidgetBlueprintGeneratedClass.h"
#include "Blueprint/WidgetBlueprintLibrary.h"
#include "Components/Button.h"
#include "Dom/JsonObject.h"
#include "Dom/JsonValue.h"
#include "EdGraph/EdGraph.h"
#include "EdGraphSchema_K2.h"
#include "Editor.h"
#include "Framework/Application/SlateApplication.h"
#include "Framework/Application/SlateUser.h"
#include "GameFramework/PlayerController.h"
#include "GenericPlatform/ICursor.h"
#include "Kismet2/BlueprintEditorUtils.h"
#include "Kismet2/KismetEditorUtilities.h"
#include "PlaytestInternal.h"
#include "Tests/AutomationEditorCommon.h"
#include "UObject/Package.h"
#include "WidgetBlueprint.h"
#include "Widgets/SWindow.h"

namespace
{
	// The listing takes a user widget for something to drag or drop on only when its Blueprint overrides a mouse or drag
	// event; the C++ parent's Native handlers never call this one.
	UClass* WithBlueprint(UClass* Parent, const TCHAR* Name)
	{
		UPackage* Package = CreatePackage(*FString::Printf(TEXT("/Temp/CluewrenDragTest/%s"), Name));
		UBlueprint* Blueprint = FKismetEditorUtilities::CreateBlueprint(Parent, Package, Name, BPTYPE_Normal,
			UWidgetBlueprint::StaticClass(), UWidgetBlueprintGeneratedClass::StaticClass());
		UEdGraph* Graph = FBlueprintEditorUtils::CreateNewGraph(Blueprint, TEXT("OnDragDetected"), UEdGraph::StaticClass(), UEdGraphSchema_K2::StaticClass());
		FBlueprintEditorUtils::AddFunctionGraph<UClass>(Blueprint, Graph, false, UUserWidget::StaticClass());
		FKismetEditorUtilities::CompileBlueprint(Blueprint);
		return Blueprint->GeneratedClass;
	}

	int32 Int(const UObject* Object, const TCHAR* Name)
	{
		const FIntProperty* Property = Object ? FindFProperty<FIntProperty>(Object->GetClass(), Name) : nullptr;
		return Property ? Property->GetPropertyValue_InContainer(Object) : -1;
	}

	bool Bool(const UObject* Object, const TCHAR* Name)
	{
		const FBoolProperty* Property = Object ? FindFProperty<FBoolProperty>(Object->GetClass(), Name) : nullptr;
		return Property && Property->GetPropertyValue_InContainer(Object);
	}

	UObject* Field(const UObject* Object, const TCHAR* Name)
	{
		const FObjectPropertyBase* Property = Object ? FindFProperty<FObjectPropertyBase>(Object->GetClass(), Name) : nullptr;
		return Property ? Property->GetObjectPropertyValue_InContainer(Object) : nullptr;
	}

	FString IdOf(UWorld* World, const FString& Name, const FString& Owner = FString())
	{
		for (const TSharedPtr<FJsonValue>& Value : PlaytestUI::List(World))
		{
			const TSharedPtr<FJsonObject> Item = Value->AsObject();
			if (Item.IsValid() && Item->GetStringField(TEXT("name")) == Name && (Owner.IsEmpty() || Item->GetStringField(TEXT("owner")) == Owner))
			{
				return Item->GetStringField(TEXT("id"));
			}
		}
		return Name;
	}

	FString Drag(UWorld* World, const FString& From, const FString& To)
	{
		const TSharedRef<FJsonObject> Args = MakeShared<FJsonObject>();
		Args->SetStringField(TEXT("id"), IdOf(World, From));
		Args->SetStringField(TEXT("action"), TEXT("drag"));
		Args->SetStringField(TEXT("to"), IdOf(World, To));
		return PlaytestUI::Act(World, Args);
	}

	struct FShown
	{
		TWeakObjectPtr<UUserWidget> Source, Panel, Refuser, Holder, Filler, Presser, Neighbour;
		int32 Frames = 0;
	};
}

// Listed only in a project that has the test widgets (eng/test-plugins.ps1 -Rendered makes one), so running every editor
// test in a game's project doesn't fail on it.
IMPLEMENT_COMPLEX_AUTOMATION_TEST(FCluewrenRenderedDragTest, "Cluewren.Rendered.UiDrag",
	EAutomationTestFlags::EditorContext | EAutomationTestFlags::NonNullRHI | EAutomationTestFlags::EngineFilter)

void FCluewrenRenderedDragTest::GetTests(TArray<FString>& OutBeautifiedNames, TArray<FString>& OutTestCommands) const
{
	if (FindFirstObject<UClass>(TEXT("CluewrenTestSource"), EFindFirstObjectOptions::NativeFirst))
	{
		OutBeautifiedNames.Add(TEXT("Drags"));
		OutTestCommands.Add(FString());
	}
}

bool FCluewrenRenderedDragTest::RunTest(const FString& Parameters)
{
	UClass* Source = FindFirstObject<UClass>(TEXT("CluewrenTestSource"), EFindFirstObjectOptions::NativeFirst);
	UClass* Slot = FindFirstObject<UClass>(TEXT("CluewrenTestSlot"), EFindFirstObjectOptions::NativeFirst);
	UClass* Panel = FindFirstObject<UClass>(TEXT("CluewrenTestPanel"), EFindFirstObjectOptions::NativeFirst);
	UClass* Refuser = FindFirstObject<UClass>(TEXT("CluewrenTestRefuser"), EFindFirstObjectOptions::NativeFirst);
	UClass* Holder = FindFirstObject<UClass>(TEXT("CluewrenTestButtonHolder"), EFindFirstObjectOptions::NativeFirst);
	UClass* Presser = FindFirstObject<UClass>(TEXT("CluewrenTestPresser"), EFindFirstObjectOptions::NativeFirst);
	if (!Source || !Slot || !Panel || !Refuser || !Holder || !Presser)
	{
		AddError(TEXT("the test widgets are missing: run it through eng/test-plugins.ps1 -Rendered"));
		return false;
	}
	UClass* SourceBlueprint = WithBlueprint(Source, TEXT("WBP_DragSource"));
	UClass* SlotBlueprint = WithBlueprint(Slot, TEXT("WBP_DragSlot"));
	UClass* RefuserBlueprint = WithBlueprint(Refuser, TEXT("WBP_DragRefuser"));
	UClass* PresserBlueprint = WithBlueprint(Presser, TEXT("WBP_DragPresser"));

	const TSharedRef<FShown> Shown = MakeShared<FShown>();
	ADD_LATENT_AUTOMATION_COMMAND(FStartPIECommand(false));
	ADD_LATENT_AUTOMATION_COMMAND(FFunctionLatentCommand([this, Shown, SourceBlueprint, SlotBlueprint, RefuserBlueprint, PresserBlueprint, Panel, Holder]()
	{
		UWorld* World = GEditor->PlayWorld;
		APlayerController* Player = World ? World->GetFirstPlayerController() : nullptr;
		if (!Player || !World->GetGameViewport())
		{
			if (++Shown->Frames > 1200)
			{
				AddError(TEXT("Play In Editor didn't start"));
				return true;
			}
			return false;
		}
		auto Show = [Player](UClass* Class, const FVector2D& At, const FVector2D& Size, TFunction<void(UUserWidget*)> Before = nullptr)
		{
			UUserWidget* Widget = CreateWidget<UUserWidget>(Player, Class);
			if (Before)
			{
				Before(Widget);
			}
			Widget->AddToViewport();
			// In the viewport's DPI-scaled units, as the sizes are: the presser and its neighbour must touch.
			Widget->SetPositionInViewport(At, false);
			Widget->SetDesiredSizeInViewport(Size);
			return Widget;
		};
		Shown->Source = Show(SourceBlueprint, FVector2D(60, 60), FVector2D(140, 70));
		Shown->Refuser = Show(RefuserBlueprint, FVector2D(320, 60), FVector2D(140, 70));
		Shown->Holder = Show(Holder, FVector2D(320, 220), FVector2D(140, 70));
		// Right above the presser: where a press let go off it toward the refuser used to be released.
		Shown->Presser = Show(PresserBlueprint, FVector2D(340, 360), FVector2D(100, 50));
		Shown->Neighbour = Show(Holder, FVector2D(340, 300), FVector2D(100, 60));
		if (UButton* Next = Cast<UButton>(Field(Shown->Neighbour.Get(), TEXT("Button"))))
		{
			Next->SetClickMethod(EButtonClickMethod::MouseUp);
		}
		Shown->Panel = Show(Panel, FVector2D(60, 220), FVector2D(220, 120), [SlotBlueprint](UUserWidget* Widget)
		{
			FindFProperty<FClassProperty>(Widget->GetClass(), TEXT("SlotClass"))->SetObjectPropertyValue_InContainer(Widget, SlotBlueprint);
		});
		Shown->Frames = 0;
		return true;
	}));
	ADD_LATENT_AUTOMATION_COMMAND(FFunctionLatentCommand([Shown]() { return ++Shown->Frames > 30; }));
	ADD_LATENT_AUTOMATION_COMMAND(FFunctionLatentCommand([this, Shown]()
	{
		UWorld* World = GEditor->PlayWorld;
		if (!World || !Shown->Source.IsValid() || !Shown->Panel.IsValid() || !Shown->Refuser.IsValid() || !Shown->Holder.IsValid())
		{
			AddError(TEXT("the widgets are not on screen"));
			return true;
		}
		FSlateApplication& Slate = FSlateApplication::Get();
		const TSharedPtr<FSlateUser> User = Slate.GetCursorUser();
		const TSharedPtr<ICursor> Cursor = Slate.GetPlatformCursor();
		const FVector2D CursorWas = Cursor.IsValid() ? Cursor->GetPosition() : FVector2D::ZeroVector;
		auto Clean = [this, User, Cursor, CursorWas](const FString& After)
		{
			TestFalse(TEXT("IsDragDropping after ") + After, UWidgetBlueprintLibrary::IsDragDropping());
			TestFalse(TEXT("the mouse captured after ") + After, User->HasCapture(FSlateApplication::CursorPointerIndex));
			if (Cursor.IsValid())
			{
				const FVector2D Now = Cursor->GetPosition();
				TestTrue(FString::Printf(TEXT("the user's cursor after %s: %s, before %s"), *After, *Now.ToString(), *CursorWas.ToString()), Now == CursorWas);
			}
		};

		TestEqual(TEXT("a drop on a slot whose panel takes the drops"), Drag(World, TEXT("WBP_DragSource"), TEXT("Slot")), FString());
		const UObject* Taken = Field(Shown->Source.Get(), TEXT("Operation"));
		TestEqual(TEXT("drops the panel took"), Int(Shown->Panel.Get(), TEXT("Drops")), 1);
		TestTrue(TEXT("IsDragDropping in the panel's OnDragOver"), Bool(Shown->Panel.Get(), TEXT("bDraggingWhenOver")));
		TestTrue(TEXT("the operation's Dragged fired"), Int(Taken, TEXT("Drags")) > 0);
		TestTrue(TEXT("IsDragDropping in Dragged"), Bool(Taken, TEXT("bDraggingWhenDragged")));
		TestEqual(TEXT("the operation's Drop"), Int(Taken, TEXT("Drops")), 1);
		TestEqual(TEXT("the operation's DragCancelled after a drop"), Int(Taken, TEXT("Cancels")), 0);
		Clean(TEXT("a drop"));

		const FString Refused = Drag(World, TEXT("WBP_DragSource"), TEXT("WBP_DragRefuser"));
		TestTrue(TEXT("a refused drop answers \"didn't take the drop\": ") + Refused, Refused.EndsWith(TEXT("didn't take the drop")));
		const UObject* Cancelled = Field(Shown->Source.Get(), TEXT("Operation"));
		TestEqual(TEXT("drops offered to the refuser"), Int(Shown->Refuser.Get(), TEXT("Offered")), 1);
		TestTrue(TEXT("a second operation"), Cancelled != Taken);
		TestEqual(TEXT("the refused operation's DragCancelled"), Int(Cancelled, TEXT("Cancels")), 1);
		TestEqual(TEXT("the refused operation's Drop"), Int(Cancelled, TEXT("Drops")), 0);
		Clean(TEXT("a refused drop"));

		const FString Still = Drag(World, TEXT("Still"), TEXT("WBP_DragRefuser"));
		TestTrue(TEXT("a button answers \"can't be dragged\": ") + Still, Still.EndsWith(TEXT("can't be dragged")));
		TestEqual(TEXT("clicks on the button"), Int(Shown->Holder.Get(), TEXT("Clicks")), 0);
		const UButton* Button = Cast<UButton>(Field(Shown->Holder.Get(), TEXT("Button")));
		TestTrue(TEXT("the button let go"), Button && !Button->IsPressed());
		TestEqual(TEXT("drops offered after a press that dragged nothing"), Int(Shown->Refuser.Get(), TEXT("Offered")), 1);
		Clean(TEXT("a press that dragged nothing"));

		const FString Kept = Drag(World, TEXT("WBP_DragPresser"), TEXT("WBP_DragRefuser"));
		TestTrue(TEXT("a widget that takes the press without a drag answers \"can't be dragged\": ") + Kept, Kept.EndsWith(TEXT("can't be dragged")));
		TestEqual(TEXT("presses the widget took"), Int(Shown->Presser.Get(), TEXT("Presses")), 1);
		TestEqual(TEXT("releases sent to the widget pressed"), Int(Shown->Presser.Get(), TEXT("Ups")), 0);
		TestEqual(TEXT("clicks on the next button, which clicks on release"), Int(Shown->Neighbour.Get(), TEXT("Clicks")), 0);
		const UButton* Next = Cast<UButton>(Field(Shown->Neighbour.Get(), TEXT("Button")));
		TestTrue(TEXT("the next button is not pressed"), Next && !Next->IsPressed());
		TestEqual(TEXT("drops offered after a press without a drag"), Int(Shown->Refuser.Get(), TEXT("Offered")), 1);
		Clean(TEXT("a press without a drag next to a button"));

		UButton* Clicker = const_cast<UButton*>(Button);
		Clicker->SetClickMethod(EButtonClickMethod::MouseDown);
		const FString OnPress = Drag(World, TEXT("Still"), TEXT("WBP_DragRefuser"));
		TestTrue(TEXT("a button that clicks on the press is refused before it: ") + OnPress, OnPress.EndsWith(TEXT("a press on the button under its middle clicks it")));
		TestEqual(TEXT("clicks on a button that clicks on the press"), Int(Shown->Holder.Get(), TEXT("Clicks")), 0);
		Clicker->SetClickMethod(EButtonClickMethod::DownAndUp);

		// Slow-task modal windows don't block, so one can stand open here.
		const TSharedRef<SWindow> Modal = SNew(SWindow).Title(FText::FromString(TEXT("Cluewren test modal"))).ClientSize(FVector2D(200, 100));
		Slate.AddModalWindow(Modal, nullptr, true);
		const FString UnderModal = Drag(World, TEXT("WBP_DragSource"), TEXT("Slot"));
		Slate.DestroyWindowImmediately(Modal);
		TestTrue(TEXT("a drag under a modal window is refused: ") + UnderModal, UnderModal.Contains(TEXT("a modal window is open")));
		TestEqual(TEXT("drops after a drag under a modal window"), Int(Shown->Panel.Get(), TEXT("Drops")), 1);
		Clean(TEXT("a drag under a modal window"));

		// A button that fills the game's window: no room to let go off it.
		UUserWidget* Filler = CreateWidget<UUserWidget>(World->GetFirstPlayerController(), Shown->Holder->GetClass());
		Filler->AddToViewport(100);
		Shown->Filler = Filler;
		Shown->Frames = 0;
		return true;
	}));
	ADD_LATENT_AUTOMATION_COMMAND(FFunctionLatentCommand([Shown]() { return ++Shown->Frames > 30; }));
	ADD_LATENT_AUTOMATION_COMMAND(FFunctionLatentCommand([this, Shown]()
	{
		UWorld* World = GEditor->PlayWorld;
		UUserWidget* Filler = Shown->Filler.Get();
		if (!World || !Filler)
		{
			AddError(TEXT("the button filling the window is not on screen"));
			return true;
		}
		FSlateApplication& Slate = FSlateApplication::Get();
		const TSharedPtr<ICursor> Cursor = Slate.GetPlatformCursor();
		const FVector2D CursorWas = Cursor.IsValid() ? Cursor->GetPosition() : FVector2D::ZeroVector;
		const FString Big = IdOf(World, TEXT("Still"), Filler->GetName());
		const TSharedRef<FJsonObject> Args = MakeShared<FJsonObject>();
		Args->SetStringField(TEXT("id"), Big);
		Args->SetStringField(TEXT("action"), TEXT("drag"));
		Args->SetStringField(TEXT("to"), Big);
		const FString Filled = PlaytestUI::Act(World, Args);
		TestTrue(TEXT("a button filling the window answers \"can't be dragged\": ") + Filled, Filled.EndsWith(TEXT("can't be dragged")));
		TestEqual(TEXT("clicks on a button filling the window"), Int(Filler, TEXT("Clicks")), 0);
		const UButton* Button = Cast<UButton>(Field(Filler, TEXT("Button")));
		TestTrue(TEXT("the button filling the window let go"), Button && !Button->IsPressed());
		TestFalse(TEXT("the mouse captured after a press with no room to let go"), Slate.GetCursorUser()->HasCapture(FSlateApplication::CursorPointerIndex));
		if (Cursor.IsValid())
		{
			TestTrue(TEXT("the user's cursor after a press with no room to let go"), Cursor->GetPosition() == CursorWas);
		}
		Filler->RemoveFromParent();
		return true;
	}));
	ADD_LATENT_AUTOMATION_COMMAND(FFunctionLatentCommand([]()
	{
		GEditor->RequestEndPlayMap();
		return true;
	}));
	ADD_LATENT_AUTOMATION_COMMAND(FFunctionLatentCommand([]() { return GEditor->PlayWorld == nullptr; }));
	return true;
}

#endif
