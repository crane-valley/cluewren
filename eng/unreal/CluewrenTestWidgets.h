// Widgets for the plugin's rendered tests (Cluewren.Rendered): eng/test-plugins.ps1 -Rendered puts them in its test project.
#pragma once

#include "Blueprint/DragDropOperation.h"
#include "Blueprint/UserWidget.h"
#include "CluewrenTestWidgets.generated.h"

class UBorder;
class UButton;

UCLASS()
class UCluewrenTestOperation : public UDragDropOperation
{
	GENERATED_BODY()

public:
	UPROPERTY()
	int32 Drags = 0;
	UPROPERTY()
	int32 Drops = 0;
	UPROPERTY()
	int32 Cancels = 0;
	UPROPERTY()
	bool bDraggingWhenDragged = false;

	virtual void Dragged_Implementation(const FPointerEvent& PointerEvent) override;
	virtual void Drop_Implementation(const FPointerEvent& PointerEvent) override;
	virtual void DragCancelled_Implementation(const FPointerEvent& PointerEvent) override;
};

UCLASS(Abstract)
class UCluewrenTestBox : public UUserWidget
{
	GENERATED_BODY()

protected:
	virtual TSharedRef<SWidget> RebuildWidget() override;
	virtual void Fill(UBorder* Border) {}
};

UCLASS()
class UCluewrenTestSource : public UCluewrenTestBox
{
	GENERATED_BODY()

public:
	UPROPERTY()
	int32 Detected = 0;
	UPROPERTY()
	TObjectPtr<UDragDropOperation> Operation;

protected:
	virtual FReply NativeOnMouseButtonDown(const FGeometry& InGeometry, const FPointerEvent& InMouseEvent) override;
	virtual void NativeOnDragDetected(const FGeometry& InGeometry, const FPointerEvent& InMouseEvent, UDragDropOperation*& OutOperation) override;
};

UCLASS()
class UCluewrenTestSlot : public UCluewrenTestBox
{
	GENERATED_BODY()
};

UCLASS()
class UCluewrenTestPanel : public UCluewrenTestBox
{
	GENERATED_BODY()

public:
	UPROPERTY()
	TSubclassOf<UUserWidget> SlotClass;
	UPROPERTY()
	int32 Drops = 0;
	UPROPERTY()
	bool bDraggingWhenOver = false;

protected:
	virtual void Fill(UBorder* Border) override;
	virtual bool NativeOnDragOver(const FGeometry& InGeometry, const FDragDropEvent& InDragDropEvent, UDragDropOperation* InOperation) override;
	virtual bool NativeOnDrop(const FGeometry& InGeometry, const FDragDropEvent& InDragDropEvent, UDragDropOperation* InOperation) override;
};

UCLASS()
class UCluewrenTestPresser : public UCluewrenTestBox
{
	GENERATED_BODY()

public:
	UPROPERTY()
	int32 Presses = 0;
	UPROPERTY()
	int32 Ups = 0;

protected:
	virtual FReply NativeOnMouseButtonDown(const FGeometry& InGeometry, const FPointerEvent& InMouseEvent) override;
	virtual FReply NativeOnMouseButtonUp(const FGeometry& InGeometry, const FPointerEvent& InMouseEvent) override;
};

UCLASS()
class UCluewrenTestRefuser : public UCluewrenTestBox
{
	GENERATED_BODY()

public:
	UPROPERTY()
	int32 Offered = 0;

protected:
	virtual bool NativeOnDrop(const FGeometry& InGeometry, const FDragDropEvent& InDragDropEvent, UDragDropOperation* InOperation) override;
};

UCLASS()
class UCluewrenTestButtonHolder : public UUserWidget
{
	GENERATED_BODY()

public:
	UPROPERTY()
	int32 Clicks = 0;
	UPROPERTY()
	TObjectPtr<UButton> Button;

protected:
	virtual TSharedRef<SWidget> RebuildWidget() override;

private:
	UFUNCTION()
	void Clicked();
};
