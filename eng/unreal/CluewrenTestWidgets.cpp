#include "CluewrenTestWidgets.h"

#include "Blueprint/WidgetBlueprintLibrary.h"
#include "Blueprint/WidgetTree.h"
#include "Components/Border.h"
#include "Components/Button.h"

void UCluewrenTestOperation::Dragged_Implementation(const FPointerEvent& PointerEvent)
{
	++Drags;
	bDraggingWhenDragged = UWidgetBlueprintLibrary::IsDragDropping();
}

void UCluewrenTestOperation::Drop_Implementation(const FPointerEvent& PointerEvent)
{
	++Drops;
}

void UCluewrenTestOperation::DragCancelled_Implementation(const FPointerEvent& PointerEvent)
{
	++Cancels;
}

TSharedRef<SWidget> UCluewrenTestBox::RebuildWidget()
{
	if (WidgetTree && !WidgetTree->RootWidget)
	{
		UBorder* Border = WidgetTree->ConstructWidget<UBorder>(UBorder::StaticClass(), TEXT("Box"));
		Border->SetVisibility(ESlateVisibility::Visible);
		Border->SetBrushColor(FLinearColor(0.2f, 0.4f, 0.8f, 1.f));
		WidgetTree->RootWidget = Border;
		Fill(Border);
	}
	return Super::RebuildWidget();
}

FReply UCluewrenTestSource::NativeOnMouseButtonDown(const FGeometry& InGeometry, const FPointerEvent& InMouseEvent)
{
	return UWidgetBlueprintLibrary::DetectDragIfPressed(InMouseEvent, this, EKeys::LeftMouseButton).NativeReply;
}

void UCluewrenTestSource::NativeOnDragDetected(const FGeometry& InGeometry, const FPointerEvent& InMouseEvent, UDragDropOperation*& OutOperation)
{
	++Detected;
	Operation = NewObject<UCluewrenTestOperation>(this);
	OutOperation = Operation;
}

void UCluewrenTestPanel::Fill(UBorder* Border)
{
	Border->SetPadding(FMargin(24.f));
	if (SlotClass)
	{
		Border->SetContent(WidgetTree->ConstructWidget<UUserWidget>(SlotClass, TEXT("Slot")));
	}
}

bool UCluewrenTestPanel::NativeOnDragOver(const FGeometry& InGeometry, const FDragDropEvent& InDragDropEvent, UDragDropOperation* InOperation)
{
	// Slate has already let go of the operation when it offers the drop: IsDragDropping is false in OnDrop.
	bDraggingWhenOver = UWidgetBlueprintLibrary::IsDragDropping();
	return false;
}

bool UCluewrenTestPanel::NativeOnDrop(const FGeometry& InGeometry, const FDragDropEvent& InDragDropEvent, UDragDropOperation* InOperation)
{
	++Drops;
	return true;
}

FReply UCluewrenTestPresser::NativeOnMouseButtonDown(const FGeometry& InGeometry, const FPointerEvent& InMouseEvent)
{
	++Presses;
	return FReply::Handled();
}

FReply UCluewrenTestPresser::NativeOnMouseButtonUp(const FGeometry& InGeometry, const FPointerEvent& InMouseEvent)
{
	++Ups;
	return FReply::Handled();
}

bool UCluewrenTestRefuser::NativeOnDrop(const FGeometry& InGeometry, const FDragDropEvent& InDragDropEvent, UDragDropOperation* InOperation)
{
	++Offered;
	return false;
}

TSharedRef<SWidget> UCluewrenTestButtonHolder::RebuildWidget()
{
	if (WidgetTree && !WidgetTree->RootWidget)
	{
		Button = WidgetTree->ConstructWidget<UButton>(UButton::StaticClass(), TEXT("Still"));
		Button->OnClicked.AddDynamic(this, &UCluewrenTestButtonHolder::Clicked);
		WidgetTree->RootWidget = Button;
	}
	return Super::RebuildWidget();
}

void UCluewrenTestButtonHolder::Clicked()
{
	++Clicks;
}
