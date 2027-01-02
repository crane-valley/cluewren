// What paths, values and controls come out as, in the editor and in Play In Editor: Automation RunTests Cluewren.Results
#include "Misc/AutomationTest.h"

#if WITH_DEV_AUTOMATION_TESTS && WITH_EDITOR

#include "Blueprint/UserWidget.h"
#include "Blueprint/WidgetBlueprintGeneratedClass.h"
#include "Blueprint/WidgetTree.h"
#include "Components/Border.h"
#include "Components/Button.h"
#include "Components/ComboBoxString.h"
#include "Components/EditableText.h"
#include "Components/EditableTextBox.h"
#include "Components/MultiLineEditableTextBox.h"
#include "Components/RichTextBlock.h"
#include "Components/SceneComponent.h"
#include "Components/Slider.h"
#include "Components/VerticalBox.h"
#include "Dom/JsonObject.h"
#include "Dom/JsonValue.h"
#include "Editor.h"
#include "Engine/Blueprint.h"
#include "Engine/GameViewportClient.h"
#include "Engine/UserDefinedEnum.h"
#include "Engine/World.h"
#include "GameFramework/Pawn.h"
#include "GameFramework/PlayerController.h"
#include "GameFramework/WorldSettings.h"
#include "InputActionValue.h"
#include "InputCoreTypes.h"
#include "Kismet2/EnumEditorUtils.h"
#include "Kismet2/KismetEditorUtilities.h"
#include "Materials/Material.h"
#include "PlaytestInternal.h"
#include "PlaytestJson.h"
#include "PlaytestRefusal.h"
#include "PlaytestSocket.h"
#include "PlaytestSubsystem.h"
#include "StructUtils/InstancedStruct.h"
#include "Tests/AutomationEditorCommon.h"
#include "UObject/Package.h"
#include "UObject/StrongObjectPtr.h"
#include "UObject/StructOnScope.h"
#include "UObject/UnrealType.h"
#include "WidgetBlueprint.h"

namespace
{
	const TCHAR* const SystemLibrary = TEXT("/Script/Engine.KismetSystemLibrary");

	struct FResultArgument
	{
		FResultArgument(FAutomationTestBase& Test, const TCHAR* Library, const TCHAR* Function, const TCHAR* Name)
		{
			const UClass* Owner = FindObject<UClass>(nullptr, Library);
			Of = Owner ? Owner->FindFunctionByName(Function) : nullptr;
			Property = Of ? Of->FindPropertyByName(Name) : nullptr;
			if (!Property)
			{
				Test.AddError(FString::Printf(TEXT("no %s of %s.%s"), Name, Library, Function));
				return;
			}
			Scope = MakeUnique<FStructOnScope>(Of);
			Value = Property->ContainerPtrToValuePtr<void>(Scope->GetStructMemory());
		}

		bool Set(const TSharedPtr<FJsonValue>& Json)
		{
			Error.Reset();
			return Property && PlaytestJson::JsonToProperty(Property, Value, Json, Error);
		}

		bool Set(const FString& Text)
		{
			return Set(MakeShared<FJsonValueString>(Text));
		}

		FString Text() const
		{
			FString Out;
			const TSharedPtr<FJsonValue> Json = Property ? PlaytestJson::PropertyToJson(Property, Value) : nullptr;
			if (Json.IsValid() && !Json->TryGetString(Out))
			{
				Out = PlaytestJson::Write(Json);
			}
			return Out;
		}

		UFunction* Of = nullptr;
		FProperty* Property = nullptr;
		TUniquePtr<FStructOnScope> Scope;
		void* Value = nullptr;
		FString Error;
	};
}

IMPLEMENT_SIMPLE_AUTOMATION_TEST(FCluewrenResultsPathsTest, "Cluewren.Results.Paths",
	EAutomationTestFlags::EditorContext | EAutomationTestFlags::EngineFilter)

bool FCluewrenResultsPathsTest::RunTest(const FString& Parameters)
{
	using PlaytestJson::OneSlash;
	using PlaytestJson::ResolveClass;
	using PlaytestJson::ResolveObject;

	TestEqual(TEXT("repeated slashes"), OneSlash(TEXT("//Game///Maps//Level.Level")), FString(TEXT("/Game/Maps/Level.Level")));
	TestEqual(TEXT("a URL"), OneSlash(TEXT("https://example.com//a")), FString(TEXT("https://example.com/a")));

	const UObject* Library = StaticFindObject(UObject::StaticClass(), nullptr, TEXT("/Script/Engine.Default__KismetSystemLibrary"));
	TestNotNull(TEXT("the library"), Library);
	TestTrue(TEXT("an object by a path with a double slash"), ResolveObject(TEXT("/Script//Engine.Default__KismetSystemLibrary")) == Library);
	TestTrue(TEXT("an object by a path with a double slash in front"), ResolveObject(TEXT("//Script/Engine.Default__KismetSystemLibrary")) == Library);
	for (const TCHAR* Missing : {TEXT("/"), TEXT("//"), TEXT("///"), TEXT("/Game/"), TEXT("/Game//"), TEXT("/Game//Missing"), TEXT("/Game//Missing.Missing"),
		TEXT("//Game/Missing"), TEXT("Material'/Game//Missing.Missing'"), TEXT("//Game/../Engine/EngineMaterials/DefaultMaterial")})
	{
		TestNull(FString::Printf(TEXT("nothing at %s"), Missing), ResolveObject(Missing));
		TestNull(FString::Printf(TEXT("still nothing at %s"), Missing), ResolveObject(Missing));
		TestNull(FString::Printf(TEXT("no class at %s"), Missing), ResolveClass(Missing));
	}

	const TCHAR* Material = TEXT("/Engine/EngineMaterials/DefaultMaterial");
	TestNotNull(TEXT("a short asset path"), Cast<UMaterial>(ResolveObject(Material)));
	TestNotNull(TEXT("a short asset path, its package loaded"), Cast<UMaterial>(ResolveObject(Material)));
	const TCHAR* Sky = TEXT("/Engine/EngineSky/BP_Sky_Sphere");
	TestNotNull(TEXT("a Blueprint's short path"), Cast<UBlueprint>(ResolveObject(Sky)));
	const UClass* SkyClass = ResolveClass(Sky);
	TestEqual(TEXT("a Blueprint's short path as a class"), GetPathNameSafe(SkyClass), FString(TEXT("/Engine/EngineSky/BP_Sky_Sphere.BP_Sky_Sphere_C")));
	TestTrue(TEXT("a Blueprint's full path as a class"), SkyClass && ResolveClass(TEXT("/Engine/EngineSky/BP_Sky_Sphere.BP_Sky_Sphere")) == SkyClass);

	FResultArgument Class(*this, TEXT("/Script/Engine.GameplayStatics"), TEXT("GetAllActorsOfClass"), TEXT("ActorClass"));
	TestTrue(TEXT("a class argument by a short path: ") + Class.Error, Class.Set(Sky));
	const FClassProperty* ClassProperty = CastField<FClassProperty>(Class.Property);
	TestTrue(TEXT("its class"), ClassProperty && SkyClass && ClassProperty->GetObjectPropertyValue(Class.Value) == SkyClass);

	FResultArgument Soft(*this, SystemLibrary, TEXT("Conv_SoftObjectReferenceToString"), TEXT("SoftObjectReference"));
	TestTrue(TEXT("a soft reference with a double slash"), Soft.Set(TEXT("/Engine//EngineMaterials/DefaultMaterial")));
	TestEqual(TEXT("its path"), Soft.Text(), FString(TEXT("/Engine/EngineMaterials/DefaultMaterial.DefaultMaterial")));
	FResultArgument Name(*this, SystemLibrary, TEXT("PrintString"), TEXT("Key"));
	TestTrue(TEXT("a name with a double slash"), Name.Set(TEXT("/Game//Level")));
	TestEqual(TEXT("the name"), Name.Text(), FString(TEXT("/Game/Level")));
	TestTrue(TEXT("a name out of its root, with a double slash in front"), Name.Set(TEXT("//Game/../Level")));
	TestFalse(TEXT("is refused as with one slash"), PlaytestRefusal::RefusedValue(Name.Property, Name.Value).IsEmpty());
	FResultArgument Struct(*this, SystemLibrary, TEXT("SetCollisionProfileNameProperty"), TEXT("Value"));
	TestTrue(TEXT("a struct as text with a double slash"), Struct.Set(TEXT("(Name=\"/Game//Level\")")));
	TestTrue(TEXT("the struct's name: ") + Struct.Text(), Struct.Text().Contains(TEXT("\"/Game/Level\"")));
	TestFalse(TEXT("a struct as text with a double slash as an escape"), Struct.Set(TEXT("(Name=\"/Game/\\x2fLevel\")")));
	return true;
}

IMPLEMENT_SIMPLE_AUTOMATION_TEST(FCluewrenResultsValuesTest, "Cluewren.Results.Values",
	EAutomationTestFlags::EditorContext | EAutomationTestFlags::EngineFilter)

bool FCluewrenResultsValuesTest::RunTest(const FString& Parameters)
{
	FResultArgument Trace(*this, SystemLibrary, TEXT("LineTraceSingle"), TEXT("DrawDebugType"));
	for (const TCHAR* Name : {TEXT("ForOneFrame"), TEXT("For One Frame")})
	{
		TestTrue(FString::Printf(TEXT("a native enum is written as %s: %s"), Name, *Trace.Error), Trace.Set(Name));
		TestEqual(TEXT("and read by its name in the code"), Trace.Text(), FString(TEXT("ForOneFrame")));
	}
	FResultArgument Scale(*this, TEXT("/Script/Engine.GameplayStatics"), TEXT("BeginDeferredActorSpawnFromClass"), TEXT("TransformScaleMethod"));
	TestTrue(TEXT("an enum class is written"), Scale.Set(TEXT("OverrideRootScale")));
	TestEqual(TEXT("and read by its name in the code"), Scale.Text(), FString(TEXT("OverrideRootScale")));

	UUserDefinedEnum* Made = Cast<UUserDefinedEnum>(FEnumEditorUtils::CreateUserDefinedEnum(GetTransientPackage(), TEXT("E_CluewrenDoor"), RF_Public | RF_Transient));
	FByteProperty* Byte = CastField<FByteProperty>(Trace.Property);
	if (TestNotNull(TEXT("an enum made in the editor"), Made) && TestNotNull(TEXT("a byte argument"), Byte))
	{
		FEnumEditorUtils::AddNewEnumeratorForUserDefinedEnum(Made);
		FEnumEditorUtils::SetEnumeratorDisplayName(Made, 0, FText::FromString(TEXT("Half Open")));
		UEnum* const Before = Byte->Enum;
		Byte->Enum = Made;
		Byte->SetPropertyValue(Trace.Value, 0);
		TestEqual(TEXT("is read by the name its maker gave it"), Trace.Text(), FString(TEXT("Half Open")));
		Byte->Enum = Before;
	}

	FResultArgument Instanced(*this, TEXT("/Script/Engine.BlueprintInstancedStructLibrary"), TEXT("EqualEqual_InstancedStruct"), TEXT("A"));
	FResultArgument Input(*this, TEXT("/Script/EnhancedInput.EnhancedInputLibrary"), TEXT("Conv_InputActionValueToAxis2D"), TEXT("InValue"));
	FResultArgument Plain(*this, SystemLibrary, TEXT("SphereTraceSingle"), TEXT("Start"));
	if (!Instanced.Property || !Input.Property || !Plain.Property)
	{
		return false;
	}
	static_cast<FInstancedStruct*>(Instanced.Value)->InitializeAs<FVector2D>(3.0, 4.0);
	TestTrue(TEXT("a struct without fields of its own is read as its text: ") + Instanced.Text(),
		Instanced.Text().Contains(TEXT("Vector2D")) && Instanced.Text().Contains(TEXT("X=3")));
	*static_cast<FInputActionValue*>(Input.Value) = FInputActionValue(FVector2D(1.0, -0.5));
	TestEqual(TEXT("an input action's value"), Input.Text(), FString(TEXT("X=1.000 Y=-0.500")));
	TestTrue(TEXT("a struct with fields stays an object"), PlaytestJson::PropertyToJson(Plain.Property, Plain.Value)->Type == EJson::Object);
	return true;
}

IMPLEMENT_SIMPLE_AUTOMATION_TEST(FCluewrenResultsNoGameTest, "Cluewren.Results.NoGame",
	EAutomationTestFlags::EditorContext | EAutomationTestFlags::EngineFilter)

bool FCluewrenResultsNoGameTest::RunTest(const FString& Parameters)
{
	UWorld* Editor = GEditor->GetEditorWorldContext().World();
	const UPlaytestSubsystem* Bridge = UPlaytestSubsystem::Get();
	if (!Editor || !Bridge || Bridge->GetGameWorld())
	{
		AddError(TEXT("no level open in the editor, or a game is running"));
		return false;
	}
	TestNull(TEXT("an actor of the level open in the editor"), PlaytestJson::ResolveObject(Editor->GetWorldSettings()->GetPathName()));
	TestNull(TEXT("the level open in the editor"), PlaytestJson::ResolveObject(Editor->GetPathName()));
	TestNotNull(TEXT("an asset"), PlaytestJson::ResolveObject(TEXT("/Engine/EngineMaterials/DefaultMaterial")));
	TestNotNull(TEXT("a class"), PlaytestJson::ResolveClass(TEXT("/Script/Engine.Actor")));
	return true;
}

IMPLEMENT_SIMPLE_AUTOMATION_TEST(FCluewrenResultsLeakTest, "Cluewren.Results.Leak",
	EAutomationTestFlags::EditorContext | EAutomationTestFlags::EngineFilter)

bool FCluewrenResultsLeakTest::RunTest(const FString& Parameters)
{
	TestTrue(TEXT("more in every sample"), FPlaytestDetectors::Leaks({10, 20, 40, 60, 90}));
	TestTrue(TEXT("more in most samples"), FPlaytestDetectors::Leaks({0, 20, 40, 40, 90}));
	TestFalse(TEXT("one wave"), FPlaytestDetectors::Leaks({0, 0, 200, 200, 200}));
	TestFalse(TEXT("two waves"), FPlaytestDetectors::Leaks({0, 100, 100, 200, 200}));
	TestFalse(TEXT("once fewer"), FPlaytestDetectors::Leaks({10, 40, 30, 60, 90}));
	TestFalse(TEXT("few more"), FPlaytestDetectors::Leaks({1, 10, 20, 30, 40}));
	return true;
}

IMPLEMENT_SIMPLE_AUTOMATION_TEST(FCluewrenResultsLevelNameTest, "Cluewren.Results.LevelInstanceName",
	EAutomationTestFlags::EditorContext | EAutomationTestFlags::EngineFilter)

bool FCluewrenResultsLevelNameTest::RunTest(const FString& Parameters)
{
	for (const TCHAR* Function : {TEXT("LoadLevelInstance"), TEXT("LoadLevelInstanceBySoftObjectPtr")})
	{
		FResultArgument Name(*this, TEXT("/Script/Engine.LevelStreamingDynamic"), Function, TEXT("OptionalLevelNameOverride"));
		const auto Refused = [&Name](const TCHAR* Text)
		{
			return Name.Set(Text) ? PlaytestRefusal::RefusedNames(Name.Of, Name.Scope->GetStructMemory()) : FString();
		};
		for (const TCHAR* Ends : {TEXT("/Room"), TEXT("//Room"), TEXT("Rooms//Room")})
		{
			const FString Why = Refused(Ends);
			TestTrue(FString::Printf(TEXT("%s of a level named %s is refused: %s"), Function, Ends, *Why), Why.Contains(TEXT("is refused")));
		}
		for (const TCHAR* Fits : {TEXT(""), TEXT("Room"), TEXT("Rooms/Room")})
		{
			TestEqual(FString::Printf(TEXT("%s of a level named \"%s\""), Function, Fits), Refused(Fits), FString());
		}
	}
	return true;
}

IMPLEMENT_SIMPLE_AUTOMATION_TEST(FCluewrenResultsLimitsTest, "Cluewren.Results.Limits",
	EAutomationTestFlags::EditorContext | EAutomationTestFlags::EngineFilter)

bool FCluewrenResultsLimitsTest::RunTest(const FString& Parameters)
{
	for (const int32 Num : {3, 4000, 4001, 10000})
	{
		const bool bCut = Num > 4000;
		const FString Note = FString::Printf(TEXT("(%d more, %d in all)"), Num - 4000, Num);

		FResultArgument Array(*this, TEXT("/Script/Engine.KismetArrayLibrary"), TEXT("Array_Add"), TEXT("TargetArray"));
		FResultArgument Set(*this, TEXT("/Script/Engine.BlueprintSetLibrary"), TEXT("Set_Add"), TEXT("TargetSet"));
		FResultArgument Map(*this, TEXT("/Script/Engine.BlueprintMapLibrary"), TEXT("Map_Add"), TEXT("TargetMap"));
		const FArrayProperty* ArrayProperty = CastField<FArrayProperty>(Array.Property);
		const FSetProperty* SetProperty = CastField<FSetProperty>(Set.Property);
		const FMapProperty* MapProperty = CastField<FMapProperty>(Map.Property);
		if (!ArrayProperty || !SetProperty || !MapProperty)
		{
			AddError(TEXT("the library's arguments are no containers"));
			return false;
		}
		FScriptArrayHelper(ArrayProperty, Array.Value).AddValues(Num);
		FScriptSetHelper Elements(SetProperty, Set.Value);
		FScriptMapHelper Pairs(MapProperty, Map.Value);
		for (int32 i = 0; i < Num; ++i)
		{
			Elements.AddElement(&i);
			Pairs.AddPair(&i, &i);
		}

		for (const FResultArgument* List : {&Array, &Set})
		{
			const TArray<TSharedPtr<FJsonValue>> Items = PlaytestJson::PropertyToJson(List->Property, List->Value)->AsArray();
			const FString What = FString::Printf(TEXT("%s of %d"), *List->Property->GetName(), Num);
			TestEqual(What + TEXT(": items"), Items.Num(), bCut ? 4001 : Num);
			TestTrue(What + TEXT(": the last one"), Items.Num() > 0 && Items.Last()->Type == (bCut ? EJson::String : EJson::Number));
			if (bCut && Items.Num() > 0)
			{
				TestEqual(What + TEXT(": the note"), Items.Last()->AsString(), Note);
			}
		}
		const TSharedPtr<FJsonObject> Object = PlaytestJson::PropertyToJson(Map.Property, Map.Value)->AsObject();
		TestEqual(FString::Printf(TEXT("a map of %d: keys"), Num), Object->Values.Num(), bCut ? 4001 : Num);
		FString Said;
		Object->TryGetStringField(TEXT("..."), Said);
		TestEqual(FString::Printf(TEXT("a map of %d: the note"), Num), Said, bCut ? Note : FString());
	}

	TMap<FName, FText> Dotted = {{FName(TEXT("...")), FText::FromString(TEXT("the game's"))}};
	for (int32 i = 0; i < 4000; ++i)
	{
		Dotted.Add(FName(TEXT("Key"), i + 1), FText::GetEmpty());
	}
	const FMapProperty* Names = FindFProperty<FMapProperty>(UUserDefinedEnum::StaticClass(), TEXT("DisplayNameMap"));
	if (TestNotNull(TEXT("a map of the engine with names as keys"), Names))
	{
		const TSharedPtr<FJsonObject> Object = PlaytestJson::PropertyToJson(Names, &Dotted)->AsObject();
		TestEqual(TEXT("a cut map that has the note's key: its own value"), Object->GetStringField(TEXT("...")), FString(TEXT("the game's")));
		TestEqual(TEXT("a cut map that has the note's key: the note"), Object->GetStringField(TEXT("....")), FString(TEXT("(1 more, 4001 in all)")));
	}

	const auto Sent = [](const FString& Text)
	{
		TSharedRef<FJsonObject> Message = MakeShared<FJsonObject>();
		Message->SetStringField(TEXT("type"), TEXT("response"));
		Message->SetNumberField(TEXT("id"), 7);
		Message->SetBoolField(TEXT("ok"), true);
		Message->SetStringField(TEXT("result"), Text);
		const TArray<uint8> Bytes = FPlaytestSocket::Encode(Message);
		const TSharedPtr<FJsonObject> Out = PlaytestJson::Parse(FString(FUTF8ToTCHAR(reinterpret_cast<const ANSICHAR*>(Bytes.GetData()), Bytes.Num())));
		return Out.IsValid() ? Out.ToSharedRef() : MakeShared<FJsonObject>();
	};
	const TSharedRef<FJsonObject> Small = Sent(TEXT("x"));
	TestTrue(TEXT("an answer that fits"), Small->GetBoolField(TEXT("ok")) && Small->GetStringField(TEXT("result")) == TEXT("x"));
	const TSharedRef<FJsonObject> Large = Sent(FString::ChrN(16 * 1024 * 1024, TEXT('x')));
	TestEqual(TEXT("the id of an answer over the frame limit"), Large->GetNumberField(TEXT("id")), 7.0);
	TestFalse(TEXT("an answer over the frame limit is an error"), Large->GetBoolField(TEXT("ok")));
	TestEqual(TEXT("its status"), Large->GetNumberField(TEXT("status")), 500.0);
	TestEqual(TEXT("its text"), Large->GetStringField(TEXT("error")), FString(TEXT("The answer is larger than 16 MiB: read a part of it")));
	return true;
}

IMPLEMENT_SIMPLE_AUTOMATION_TEST(FCluewrenResultsBoolsTest, "Cluewren.Results.Bools",
	EAutomationTestFlags::EditorContext | EAutomationTestFlags::EngineFilter)

bool FCluewrenResultsBoolsTest::RunTest(const FString& Parameters)
{
	FResultArgument Flag(*this, SystemLibrary, TEXT("PrintString"), TEXT("bPrintToScreen"));
	const FBoolProperty* Property = CastField<FBoolProperty>(Flag.Property);
	if (!Property)
	{
		return false;
	}
	const auto Reads = [this, &Flag, Property](const FString& What, const TSharedPtr<FJsonValue>& Json, bool bExpected)
	{
		Property->SetPropertyValue(Flag.Value, !bExpected);
		TestTrue(What + TEXT(" is read: ") + Flag.Error, Flag.Set(Json));
		TestEqual(What, Property->GetPropertyValue(Flag.Value), bExpected);
	};
	for (const TCHAR* Yes : {TEXT("true"), TEXT("TRUE"), TEXT("yes"), TEXT("Yes"), TEXT("on"), TEXT("ON"), TEXT("1")})
	{
		Reads(Yes, MakeShared<FJsonValueString>(Yes), true);
	}
	for (const TCHAR* No : {TEXT("false"), TEXT("False"), TEXT("no"), TEXT("NO"), TEXT("off"), TEXT("Off"), TEXT("0")})
	{
		Reads(No, MakeShared<FJsonValueString>(No), false);
	}
	Reads(TEXT("a JSON true"), MakeShared<FJsonValueBoolean>(true), true);
	Reads(TEXT("a JSON false"), MakeShared<FJsonValueBoolean>(false), false);
	Reads(TEXT("the number 1"), MakeShared<FJsonValueNumber>(1), true);
	Reads(TEXT("the number 0"), MakeShared<FJsonValueNumber>(0), false);

	const TMap<FString, TSharedPtr<FJsonValue>> Wrong = {
		{TEXT("\"locked\""), MakeShared<FJsonValueString>(TEXT("locked"))},
		{TEXT("\"\""), MakeShared<FJsonValueString>(TEXT(""))},
		{TEXT("2"), MakeShared<FJsonValueNumber>(2)},
		{TEXT("null"), MakeShared<FJsonValueNull>()},
		{TEXT("[]"), MakeShared<FJsonValueArray>(TArray<TSharedPtr<FJsonValue>>())},
	};
	for (const TPair<FString, TSharedPtr<FJsonValue>>& Pair : Wrong)
	{
		Property->SetPropertyValue(Flag.Value, true);
		TestFalse(Pair.Key + TEXT(" is refused"), Flag.Set(Pair.Value));
		TestEqual(Pair.Key + TEXT(": the error"), Flag.Error, TEXT("bPrintToScreen: expected true or false, not ") + Pair.Key);
		TestTrue(Pair.Key + TEXT(": the value stays"), Property->GetPropertyValue(Flag.Value));
	}
	return true;
}

namespace
{
	struct FPlayScreen
	{
		TWeakObjectPtr<UUserWidget> Widget;
		TWeakObjectPtr<USlider> Slider;
		TWeakObjectPtr<UComboBoxString> Combo;
		int32 Frames = 0;
	};

	void BuildScreen(FPlayScreen& Screen, APlayerController* Player, UClass* Class)
	{
		UUserWidget* Widget = CreateWidget<UUserWidget>(Player, Class);
		UWidgetTree* Tree = Widget->WidgetTree;
		UVerticalBox* Box = Tree->ConstructWidget<UVerticalBox>();
		Tree->RootWidget = Box;
		UBorder* Disabled = Tree->ConstructWidget<UBorder>();
		Disabled->SetIsEnabled(false);
		UBorder* Ignored = Tree->ConstructWidget<UBorder>();
		Ignored->SetVisibility(ESlateVisibility::HitTestInvisible);
		UBorder* Passing = Tree->ConstructWidget<UBorder>();
		Passing->SetVisibility(ESlateVisibility::SelfHitTestInvisible);
		Box->AddChild(Disabled);
		Box->AddChild(Ignored);
		Box->AddChild(Passing);
		Disabled->AddChild(Tree->ConstructWidget<UButton>(UButton::StaticClass(), TEXT("InDisabled")));
		Ignored->AddChild(Tree->ConstructWidget<UButton>(UButton::StaticClass(), TEXT("InIgnored")));
		Passing->AddChild(Tree->ConstructWidget<UButton>(UButton::StaticClass(), TEXT("InPassing")));
		UButton* Unhit = Tree->ConstructWidget<UButton>(UButton::StaticClass(), TEXT("Unhit"));
		Unhit->SetVisibility(ESlateVisibility::SelfHitTestInvisible);
		Box->AddChild(Unhit);
		USlider* Slider = Tree->ConstructWidget<USlider>(USlider::StaticClass(), TEXT("Volume"));
		UComboBoxString* Combo = Tree->ConstructWidget<UComboBoxString>(UComboBoxString::StaticClass(), TEXT("Quality"));
		Combo->AddOption(TEXT("Low"));
		Combo->AddOption(TEXT("High"));
		Combo->SetSelectedOption(TEXT("Low"));
		Box->AddChild(Slider);
		Box->AddChild(Combo);
		URichTextBlock* Hint = Tree->ConstructWidget<URichTextBlock>(URichTextBlock::StaticClass(), TEXT("Hint"));
		Hint->SetText(FText::FromString(TEXT("Press <key>E</> to buy for 5 <img id=\"Coin\"/> &amp; leave")));
		UEditableTextBox* NameBox = Tree->ConstructWidget<UEditableTextBox>(UEditableTextBox::StaticClass(), TEXT("PlayerName"));
		NameBox->SetText(FText::FromString(TEXT("Ada")));
		UEditableText* Server = Tree->ConstructWidget<UEditableText>(UEditableText::StaticClass(), TEXT("Server"));
		Server->SetText(FText::FromString(TEXT("north")));
		UEditableTextBox* Secret = Tree->ConstructWidget<UEditableTextBox>(UEditableTextBox::StaticClass(), TEXT("Secret"));
		Secret->SetIsPassword(true);
		Secret->SetText(FText::FromString(TEXT("hidden words")));
		UMultiLineEditableTextBox* Letter = Tree->ConstructWidget<UMultiLineEditableTextBox>(UMultiLineEditableTextBox::StaticClass(), TEXT("Letter"));
		Letter->SetText(FText::FromString(TEXT("Dear Ada")));
		for (UWidget* Added : TArray<UWidget*>{Hint, NameBox, Server, Secret, Letter})
		{
			Box->AddChild(Added);
		}
		Widget->AddToViewport();
		Screen.Widget = Widget;
		Screen.Slider = Slider;
		Screen.Combo = Combo;
	}

	void SendKey(const TCHAR* Mode)
	{
		TSharedRef<FJsonObject> Args = MakeShared<FJsonObject>();
		Args->SetStringField(TEXT("key"), TEXT("W"));
		Args->SetStringField(TEXT("mode"), Mode);
		PlaytestOps::Handle(*UPlaytestSubsystem::Get(), 0, TEXT("key"), Args);
	}

	TSharedPtr<FJsonObject> ListedItem(UWorld* World, const FString& Name)
	{
		for (const TSharedPtr<FJsonValue>& Value : PlaytestUI::List(World))
		{
			const TSharedPtr<FJsonObject> Item = Value->AsObject();
			if (Item.IsValid() && Item->GetStringField(TEXT("name")) == Name)
			{
				return Item;
			}
		}
		return nullptr;
	}
}

IMPLEMENT_SIMPLE_AUTOMATION_TEST(FCluewrenResultsPlayTest, "Cluewren.Results.Play",
	EAutomationTestFlags::EditorContext | EAutomationTestFlags::EngineFilter)

bool FCluewrenResultsPlayTest::RunTest(const FString& Parameters)
{
	UPackage* Package = CreatePackage(TEXT("/Temp/CluewrenResultsTest/WBP_Results"));
	UBlueprint* Blueprint = FKismetEditorUtilities::CreateBlueprint(UUserWidget::StaticClass(), Package, TEXT("WBP_Results"), BPTYPE_Normal,
		UWidgetBlueprint::StaticClass(), UWidgetBlueprintGeneratedClass::StaticClass());
	FKismetEditorUtilities::CompileBlueprint(Blueprint);
	const TStrongObjectPtr<UClass> Class(Blueprint->GeneratedClass.Get());

	const TSharedRef<FPlayScreen> Screen = MakeShared<FPlayScreen>();
	ADD_LATENT_AUTOMATION_COMMAND(FStartPIECommand(false));
	ADD_LATENT_AUTOMATION_COMMAND(FFunctionLatentCommand([this, Screen, Class]()
	{
		UWorld* World = GEditor->PlayWorld;
		APlayerController* Player = World ? World->GetFirstPlayerController() : nullptr;
		if (!Player || !Player->GetPawn() || !World->GetGameViewport())
		{
			if (++Screen->Frames > 1200)
			{
				AddError(TEXT("Play In Editor didn't start"));
				return true;
			}
			return false;
		}
		BuildScreen(*Screen, Player, Class.Get());
		Screen->Frames = 0;
		return true;
	}));
	ADD_LATENT_AUTOMATION_COMMAND(FFunctionLatentCommand([Screen]() { return ++Screen->Frames > 5; }));
	ADD_LATENT_AUTOMATION_COMMAND(FFunctionLatentCommand([this, Screen]()
	{
		UWorld* World = GEditor->PlayWorld;
		UWorld* Editor = GEditor->GetEditorWorldContext().World();
		APlayerController* Player = World ? World->GetFirstPlayerController() : nullptr;
		USlider* Slider = Screen->Slider.Get();
		UComboBoxString* Combo = Screen->Combo.Get();
		UPlaytestSubsystem* Bridge = UPlaytestSubsystem::Get();
		if (!Player || !Player->GetPawn() || !Editor || !Slider || !Combo || !Bridge)
		{
			AddError(TEXT("no game played with the test's widgets on screen"));
			return true;
		}

		TestTrue(TEXT("the editor's level is the played copy"), PlaytestJson::ResolveObject(Editor->GetPathName()) == World);
		TestTrue(TEXT("an actor of the editor's level is the played copy"),
			PlaytestJson::ResolveObject(Editor->GetWorldSettings()->GetPathName()) == World->GetWorldSettings());
		TestTrue(TEXT("a played actor's own path"), PlaytestJson::ResolveObject(Player->GetPathName()) == Player);
		{
			const bool bDirty = Editor->GetPackage()->IsDirty();
			FActorSpawnParameters Spawn;
			Spawn.Name = TEXT("CluewrenOnlyInTheEditor");
			Spawn.ObjectFlags = RF_Transient;
			AActor* Only = Editor->SpawnActor<AActor>(Spawn);
			if (TestNotNull(TEXT("an actor only in the editor's level"), Only))
			{
				TestNull(TEXT("an actor without a played copy"), PlaytestJson::ResolveObject(Only->GetPathName()));
				Editor->DestroyActor(Only);
			}
			Editor->GetPackage()->SetDirtyFlag(bDirty);

			UPackage* OtherPackage = CreatePackage(TEXT("/Temp/CluewrenResultsTest/Other"));
			UWorld* Other = NewObject<UWorld>(OtherPackage, TEXT("Other"), RF_Transient);
			Other->WorldType = EWorldType::Editor;
			TestNull(TEXT("a level open in the editor while another is played"), PlaytestJson::ResolveObject(OtherPackage->GetName()));
			Other->WorldType = EWorldType::Inactive;
			TestTrue(TEXT("the same level, not open"), PlaytestJson::ResolveObject(OtherPackage->GetName()) == Other);
			Other->MarkAsGarbage();
		}

		const auto Call = [Bridge](const FString& Path, const FVector& To)
		{
			TSharedRef<FJsonObject> At = MakeShared<FJsonObject>();
			At->SetNumberField(TEXT("X"), To.X);
			At->SetNumberField(TEXT("Y"), To.Y);
			At->SetNumberField(TEXT("Z"), To.Z);
			TSharedRef<FJsonObject> Arguments = MakeShared<FJsonObject>();
			Arguments->SetObjectField(TEXT("NewLocation"), At);
			Arguments->SetBoolField(TEXT("bTeleport"), true);
			TSharedRef<FJsonObject> Body = MakeShared<FJsonObject>();
			Body->SetStringField(TEXT("objectPath"), Path);
			Body->SetStringField(TEXT("functionName"), TEXT("K2_SetActorLocation"));
			Body->SetObjectField(TEXT("parameters"), Arguments);
			TSharedRef<FJsonObject> Args = MakeShared<FJsonObject>();
			Args->SetStringField(TEXT("verb"), TEXT("call"));
			Args->SetObjectField(TEXT("body"), Body);
			PlaytestOps::Handle(*Bridge, 0, TEXT("rc"), Args);
		};
		UWorld* const Before = GWorld;
		const bool bBefore = GIsPlayInEditorWorld;
		TestTrue(TEXT("GWorld is the editor's between requests"), Before == Editor && !bBefore);
		APawn* Pawn = Player->GetPawn();
		const UWorld* During = nullptr;
		bool bDuring = false;
		const FDelegateHandle Moved = Pawn->GetRootComponent()->TransformUpdated.AddLambda(
			[&During, &bDuring](USceneComponent*, EUpdateTransformFlags, ETeleportType)
			{
				During = GWorld;
				bDuring = GIsPlayInEditorWorld;
			});
		Call(Pawn->GetPathName(), Pawn->GetActorLocation() + FVector(0, 0, 50));
		Pawn->GetRootComponent()->TransformUpdated.Remove(Moved);
		TestTrue(FString::Printf(TEXT("GWorld while a call runs: %s"), *GetPathNameSafe(During)), During == World && bDuring);
		TestTrue(TEXT("GWorld after the call"), GWorld == Before && GIsPlayInEditorWorld == bBefore);
		Call(TEXT("/Game/Missing.Missing"), FVector::ZeroVector);
		TestTrue(TEXT("GWorld after a call that failed"), GWorld == Before && GIsPlayInEditorWorld == bBefore);

		const auto Enabled = [this, World](const TCHAR* Name, bool bExpected)
		{
			const TSharedPtr<FJsonObject> Item = ListedItem(World, Name);
			if (TestTrue(FString::Printf(TEXT("%s is listed"), Name), Item.IsValid()))
			{
				TestEqual(FString::Printf(TEXT("%s is enabled"), Name), Item->GetBoolField(TEXT("enabled")), bExpected);
			}
		};
		Enabled(TEXT("InPassing"), true);
		Enabled(TEXT("InDisabled"), false);
		Enabled(TEXT("InIgnored"), false);
		Enabled(TEXT("Unhit"), false);

		const auto Act = [World](const TCHAR* Name, const TCHAR* Action, const TCHAR* Field, const TSharedPtr<FJsonValue>& Value, FJsonObject& Answer)
		{
			const TSharedPtr<FJsonObject> Item = ListedItem(World, Name);
			TSharedRef<FJsonObject> Args = MakeShared<FJsonObject>();
			Args->SetStringField(TEXT("id"), Item.IsValid() ? Item->GetStringField(TEXT("id")) : FString(Name));
			Args->SetStringField(TEXT("action"), Action);
			Args->SetField(Field, Value);
			return PlaytestUI::Act(World, Args, &Answer);
		};
		Player->RotationInput = FRotator::ZeroRotator;
		Player->AddYawInput(1.f);
		const double One = Player->RotationInput.Yaw;
		TestTrue(TEXT("the slider's listener counts"), One != 0);
		Slider->OnValueChanged.AddDynamic(Player, &APlayerController::AddYawInput);
		{
			Player->RotationInput = FRotator::ZeroRotator;
			FJsonObject Answer;
			TestEqual(TEXT("a slider set within its range"), Act(TEXT("Volume"), TEXT("set"), TEXT("value"), MakeShared<FJsonValueNumber>(0.5), Answer), FString());
			TestEqual(TEXT("its value"), Slider->GetValue(), 0.5f);
			TestEqual(TEXT("its events, added up"), Player->RotationInput.Yaw / One, 0.5, 0.001);
			TestEqual(TEXT("nothing to say about it"), Answer.Values.Num(), 0);
		}
		{
			Player->RotationInput = FRotator::ZeroRotator;
			FJsonObject Answer;
			TestEqual(TEXT("a slider set over its range"), Act(TEXT("Volume"), TEXT("set"), TEXT("value"), MakeShared<FJsonValueNumber>(5), Answer), FString());
			TestEqual(TEXT("the value in the range"), Slider->GetValue(), 1.f);
			TestEqual(TEXT("the events over the range, added up"), Player->RotationInput.Yaw / One, 1.0, 0.001);
			FString Note;
			Answer.TryGetStringField(TEXT("note"), Note);
			TestTrue(TEXT("what is said about it: ") + Note, Note.EndsWith(TEXT("Volume goes from 0.0 to 1.0: set to 1.0, not 5.0")));
			double Value = 0;
			TestTrue(TEXT("the value answered"), Answer.TryGetNumberField(TEXT("value"), Value) && Value == 1);
		}
		Slider->OnValueChanged.RemoveDynamic(Player, &APlayerController::AddYawInput);
		Player->RotationInput = FRotator::ZeroRotator;

		FJsonObject Ignored;
		for (const TCHAR* Action : {TEXT("click"), TEXT("set")})
		{
			const FString Why = Act(TEXT("Quality"), Action, TEXT("option"), MakeShared<FJsonValueString>(TEXT("Ultra")), Ignored);
			TestTrue(FString::Printf(TEXT("%s with an unknown option: %s"), Action, *Why), Why.EndsWith(TEXT("Quality has no option Ultra")));
			TestEqual(TEXT("the option stays"), Combo->GetSelectedOption(), FString(TEXT("Low")));
		}
		TMap<FString, FString> Shown;
		for (const PlaytestScreen::FShownText& Text : PlaytestScreen::Read(World))
		{
			Shown.Add(Text.Key, Text.Text);
			TestFalse(Text.Key + TEXT(" keeps the password to itself"), Text.Text.Contains(TEXT("hidden words")));
		}
		TestEqual(TEXT("a rich text on screen"), Shown.FindRef(TEXT("WBP_Results.Hint")), FString(TEXT("Press E to buy for 5 [Coin] & leave")));
		TestEqual(TEXT("a text box on screen"), Shown.FindRef(TEXT("WBP_Results.PlayerName")), FString(TEXT("Ada")));
		TestEqual(TEXT("a text field on screen"), Shown.FindRef(TEXT("WBP_Results.Server")), FString(TEXT("north")));
		TestEqual(TEXT("a text box of several lines on screen"), Shown.FindRef(TEXT("WBP_Results.Letter")), FString(TEXT("Dear Ada")));
		const auto Typed = [World](const TCHAR* Name)
		{
			const TSharedPtr<FJsonObject> Item = ListedItem(World, Name);
			FString Text = TEXT("(none)");
			if (Item.IsValid())
			{
				Item->TryGetStringField(TEXT("text"), Text);
			}
			return Text;
		};
		TestEqual(TEXT("a text box listed"), Typed(TEXT("PlayerName")), FString(TEXT("Ada")));
		TestEqual(TEXT("a text field listed"), Typed(TEXT("Server")), FString(TEXT("north")));
		TestEqual(TEXT("a password box listed"), Typed(TEXT("Secret")), FString(TEXT("(none)")));

		GEditor->SetPIEWorldsPaused(true);
		TestTrue(TEXT("the editor pauses the game"), World->IsPaused());
		TSharedRef<FJsonObject> Resume = MakeShared<FJsonObject>();
		Resume->SetBoolField(TEXT("paused"), false);
		PlaytestOps::Handle(*Bridge, 0, TEXT("pause"), Resume);
		TestFalse(TEXT("a resume lifts the editor's pause"), World->IsPaused());

		World->GetGameViewport()->SetIgnoreInput(true);
		SendKey(TEXT("hold"));
		Screen->Frames = 0;
		TestEqual(TEXT("click with an option"), Act(TEXT("Quality"), TEXT("click"), TEXT("option"), MakeShared<FJsonValueString>(TEXT("High")), Ignored), FString());
		TestEqual(TEXT("the option chosen"), Combo->GetSelectedOption(), FString(TEXT("High")));
		return true;
	}));
	const auto AfterFrames = [this, Screen](TFunction<void(UGameViewportClient*, bool)> Check)
	{
		ADD_LATENT_AUTOMATION_COMMAND(FFunctionLatentCommand([this, Screen, Check]()
		{
			if (++Screen->Frames <= 5)
			{
				return false;
			}
			Screen->Frames = 0;
			UWorld* World = GEditor->PlayWorld;
			const APlayerController* Player = World ? World->GetFirstPlayerController() : nullptr;
			if (TestNotNull(TEXT("the player"), Player) && World->GetGameViewport())
			{
				Check(World->GetGameViewport(), Player->IsInputKeyDown(EKeys::W));
			}
			return true;
		}));
	};
	AfterFrames([this](UGameViewportClient* Viewport, bool bDown)
	{
		TestFalse(TEXT("a key held while the game's input goes to its UI only"), bDown);
		Viewport->SetIgnoreInput(false);
		SendKey(TEXT("hold"));
	});
	AfterFrames([this](UGameViewportClient* Viewport, bool bDown)
	{
		TestTrue(TEXT("a key held otherwise"), bDown);
		Viewport->SetIgnoreInput(true);
		SendKey(TEXT("release"));
	});
	AfterFrames([this](UGameViewportClient* Viewport, bool bDown)
	{
		TestFalse(TEXT("a key let go while the input goes to the UI only"), bDown);
		Viewport->SetIgnoreInput(false);
	});
	ADD_LATENT_AUTOMATION_COMMAND(FFunctionLatentCommand([]()
	{
		GEditor->RequestEndPlayMap();
		return true;
	}));
	ADD_LATENT_AUTOMATION_COMMAND(FFunctionLatentCommand([]() { return GEditor->PlayWorld == nullptr; }));
	return true;
}

#endif
