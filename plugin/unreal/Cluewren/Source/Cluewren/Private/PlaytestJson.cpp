// Modified by Crane Valley: renamed for Cluewren; a name compared per property is an FName; nothing under .cluewren is
// resolved.
#include "PlaytestJson.h"

#include "PlaytestRefusal.h"
#include "PlaytestSubsystem.h"

#include "Engine/Engine.h"
#include "Engine/UserDefinedEnum.h"
#include "Engine/World.h"
#include "InputActionValue.h"
#include "Misc/PackageName.h"
#include "Misc/Parse.h"
#include "Serialization/JsonReader.h"
#include "Serialization/JsonSerializer.h"
#include "UObject/EnumProperty.h"
#include "Misc/EngineVersionComparison.h"
#if !UE_VERSION_OLDER_THAN(5, 5, 0)
#include "UObject/StrProperty.h"
#endif
#include "UObject/TextProperty.h"
#include "UObject/UnrealType.h"
#include "UObject/SoftObjectPtr.h"
#include "UObject/Class.h"
#include "UObject/Interface.h"
#include "UObject/Package.h"

// A set's or map's element by iterator: before 5.4 the helpers take the iterator's index
#if UE_VERSION_OLDER_THAN(5, 4, 0)
#define PLAYTEST_CONTAINER_INDEX(It) (*(It))
#else
#define PLAYTEST_CONTAINER_INDEX(It) (It)
#endif

namespace PlaytestJson
{
namespace
{
	constexpr int32 MaxItems = 4000;

	FString Cut(int32 Num)
	{
		return FString::Printf(TEXT("(%d more, %d in all)"), Num - MaxItems, Num);
	}

	FString EnumText(const UEnum* Enum, int64 Value)
	{
		if (!Enum || !Enum->IsValidEnumValue(Value))
		{
			return FString();
		}
		FString Text = Enum->IsA<UUserDefinedEnum>() ? Enum->GetDisplayNameTextByValue(Value).ToString() : FString();
		if (Text.IsEmpty())
		{
			Text = Enum->GetAuthoredNameStringByValue(Value);
		}
		return Text;
	}

	FString OpaqueText(const FStructProperty* Property, const void* ValuePtr)
	{
		FString Text;
		if (Property->Struct == FInputActionValue::StaticStruct())
		{
			Text = static_cast<const FInputActionValue*>(ValuePtr)->ToString();
		}
		else if (!TFieldIterator<FProperty>(Property->Struct))
		{
			Property->ExportTextItem_Direct(Text, ValuePtr, nullptr, nullptr, PPF_None);
		}
		return Text == TEXT("()") ? FString() : Text;
	}

	bool EnumValue(const UEnum* Enum, const TSharedPtr<FJsonValue>& Json, int64& OutValue)
	{
		double Number = 0;
		if (Json->Type == EJson::Number && Json->TryGetNumber(Number))
		{
			OutValue = (int64)Number;
			return true;
		}
		FString Text;
		if (!Json->TryGetString(Text))
		{
			return false;
		}
		if (Text.IsNumeric())
		{
			OutValue = FCString::Atoi64(*Text);
			return true;
		}
		int64 Value = FitsName(Text) ? Enum->GetValueByNameString(Text) : INDEX_NONE;
		if (Value != INDEX_NONE)
		{
			OutValue = Value;
			return true;
		}
		for (int32 i = 0; i < Enum->NumEnums(); ++i)
		{
			if (Enum->GetDisplayNameTextByIndex(i).ToString().Equals(Text, ESearchCase::IgnoreCase)
				|| Enum->GetAuthoredNameStringByIndex(i).Equals(Text, ESearchCase::IgnoreCase))
			{
				OutValue = Enum->GetValueByIndex(i);
				return true;
			}
		}
		return false;
	}

	FString KeyText(const FProperty* KeyProp, const void* KeyPtr)
	{
		TSharedPtr<FJsonValue> Key = PropertyToJson(KeyProp, KeyPtr);
		FString Text;
		if (Key.IsValid() && (Key->Type == EJson::String || Key->Type == EJson::Number || Key->Type == EJson::Boolean))
		{
			if (Key->Type == EJson::Number)
			{
				return Write(Key);
			}
			if (Key->Type == EJson::Boolean)
			{
				return Key->AsBool() ? TEXT("true") : TEXT("false");
			}
			return Key->AsString();
		}
		KeyProp->ExportTextItem_Direct(Text, KeyPtr, nullptr, nullptr, PPF_None);
		return Text;
	}

	void WriteString(FString& Out, const FString& S)
	{
		Out.AppendChar(TEXT('"'));
		for (TCHAR C : S)
		{
			switch (C)
			{
			case TEXT('"'): Out += TEXT("\\\""); break;
			case TEXT('\\'): Out += TEXT("\\\\"); break;
			case TEXT('\n'): Out += TEXT("\\n"); break;
			case TEXT('\r'): Out += TEXT("\\r"); break;
			case TEXT('\t'): Out += TEXT("\\t"); break;
			case TEXT('\b'): Out += TEXT("\\b"); break;
			case TEXT('\f'): Out += TEXT("\\f"); break;
			default:
				if (C < 0x20)
				{
					Out += FString::Printf(TEXT("\\u%04x"), (int32)C);
				}
				else
				{
					Out.AppendChar(C);
				}
			}
		}
		Out.AppendChar(TEXT('"'));
	}

	void WriteNumber(FString& Out, double V)
	{
		if (!FMath::IsFinite(V))
		{
			Out += TEXT("null");
			return;
		}
		if (V == FMath::FloorToDouble(V) && FMath::Abs(V) < 1e15)
		{
			Out += FString::Printf(TEXT("%lld"), (long long)V);
			return;
		}
		Out += FString::Printf(TEXT("%.15g"), V);
	}

	void WriteValue(FString& Out, const TSharedPtr<FJsonValue>& V);

	void WriteObject(FString& Out, const TSharedPtr<FJsonObject>& O)
	{
		Out.AppendChar(TEXT('{'));
		bool bFirst = true;
		for (const TPair<FString, TSharedPtr<FJsonValue>>& Pair : O->Values)
		{
			if (!bFirst)
			{
				Out.AppendChar(TEXT(','));
			}
			bFirst = false;
			WriteString(Out, Pair.Key);
			Out.AppendChar(TEXT(':'));
			WriteValue(Out, Pair.Value);
		}
		Out.AppendChar(TEXT('}'));
	}

	void WriteValue(FString& Out, const TSharedPtr<FJsonValue>& V)
	{
		if (!V.IsValid())
		{
			Out += TEXT("null");
			return;
		}
		switch (V->Type)
		{
		case EJson::None:
		case EJson::Null:
			Out += TEXT("null");
			break;
		case EJson::String:
			WriteString(Out, V->AsString());
			break;
		case EJson::Number:
			WriteNumber(Out, V->AsNumber());
			break;
		case EJson::Boolean:
			Out += V->AsBool() ? TEXT("true") : TEXT("false");
			break;
		case EJson::Array:
		{
			Out.AppendChar(TEXT('['));
			bool bFirst = true;
			for (const TSharedPtr<FJsonValue>& E : V->AsArray())
			{
				if (!bFirst)
				{
					Out.AppendChar(TEXT(','));
				}
				bFirst = false;
				WriteValue(Out, E);
			}
			Out.AppendChar(TEXT(']'));
			break;
		}
		case EJson::Object:
			WriteObject(Out, V->AsObject());
			break;
		}
	}
}

TSharedRef<FJsonValue> Number(double Value, bool bFromFloat)
{
	if (bFromFloat && FMath::IsFinite(Value))
	{
		// Keep a float's own precision, so 0.3f reads 0.3 and not 0.300000011920929
		Value = FCString::Atod(*FString::Printf(TEXT("%.7g"), Value));
	}
	return MakeShared<FJsonValueNumber>(Value);
}

bool IsHidden(const FProperty* Property)
{
	if (!Property)
	{
		return true;
	}
	if (Property->IsA<FMulticastDelegateProperty>())
	{
		return true;
	}
	static const FName UberGraphFrame(TEXT("UberGraphFrame"));
	return Property->GetFName() == UberGraphFrame;
}

bool TextOf(const TSharedPtr<FJsonValue>& Json, FString& OutText)
{
	if (Json.IsValid() && Json->IsNull())
	{
		OutText.Reset();
		return true;
	}
	return Json.IsValid() && Json->TryGetString(OutText);
}

bool FitsName(const FString& Text)
{
	return Text.Len() < NAME_SIZE;
}

FProperty* FindProperty(const UStruct* Struct, const FString& Name)
{
	if (!Struct || !FitsName(Name))
	{
		return nullptr;
	}
	if (FProperty* Found = Struct->FindPropertyByName(FName(*Name)))
	{
		return Found;
	}
	for (TFieldIterator<FProperty> It(Struct); It; ++It)
	{
		if (It->GetAuthoredName().Equals(Name, ESearchCase::IgnoreCase) || It->GetName().Equals(Name, ESearchCase::IgnoreCase))
		{
			return *It;
		}
	}
	return nullptr;
}

TSharedPtr<FJsonValue> PropertyToJson(const FProperty* Property, const void* ValuePtr)
{
	if (!Property || !ValuePtr)
	{
		return MakeShared<FJsonValueNull>();
	}
	if (Property->IsA<FMulticastDelegateProperty>())
	{
		return nullptr;
	}
	if (const FBoolProperty* Bool = CastField<FBoolProperty>(Property))
	{
		return MakeShared<FJsonValueBoolean>(Bool->GetPropertyValue(ValuePtr));
	}
	if (const FEnumProperty* EnumProp = CastField<FEnumProperty>(Property))
	{
		const int64 Value = EnumProp->GetUnderlyingProperty()->GetSignedIntPropertyValue(ValuePtr);
		const FString Text = EnumText(EnumProp->GetEnum(), Value);
		if (Text.IsEmpty())
		{
			return Number((double)Value);
		}
		return MakeShared<FJsonValueString>(Text);
	}
	if (const FByteProperty* Byte = CastField<FByteProperty>(Property))
	{
		const uint8 Value = Byte->GetPropertyValue(ValuePtr);
		if (Byte->Enum)
		{
			const FString Text = EnumText(Byte->Enum, Value);
			if (!Text.IsEmpty())
			{
				return MakeShared<FJsonValueString>(Text);
			}
		}
		return Number(Value);
	}
	if (const FNumericProperty* Numeric = CastField<FNumericProperty>(Property))
	{
		if (Numeric->IsFloatingPoint())
		{
			return Number(Numeric->GetFloatingPointPropertyValue(ValuePtr), Property->IsA<FFloatProperty>());
		}
		if (Property->IsA<FUInt64Property>())
		{
			return Number((double)Numeric->GetUnsignedIntPropertyValue(ValuePtr));
		}
		return Number((double)Numeric->GetSignedIntPropertyValue(ValuePtr));
	}
	if (const FStrProperty* Str = CastField<FStrProperty>(Property))
	{
		return MakeShared<FJsonValueString>(Str->GetPropertyValue(ValuePtr));
	}
	if (const FNameProperty* Name = CastField<FNameProperty>(Property))
	{
		return MakeShared<FJsonValueString>(Name->GetPropertyValue(ValuePtr).ToString());
	}
	if (const FTextProperty* Text = CastField<FTextProperty>(Property))
	{
		return MakeShared<FJsonValueString>(Text->GetPropertyValue(ValuePtr).ToString());
	}
	if (const FSoftObjectProperty* Soft = CastField<FSoftObjectProperty>(Property))
	{
		const FSoftObjectPtr& Ptr = *static_cast<const FSoftObjectPtr*>(ValuePtr);
		return MakeShared<FJsonValueString>(Ptr.ToSoftObjectPath().ToString());
	}
	if (const FObjectPropertyBase* Obj = CastField<FObjectPropertyBase>(Property))
	{
		const UObject* Value = Obj->GetObjectPropertyValue(ValuePtr);
		return MakeShared<FJsonValueString>(Value ? Value->GetPathName() : FString());
	}
	if (const FInterfaceProperty* Interface = CastField<FInterfaceProperty>(Property))
	{
		const FScriptInterface& Value = *static_cast<const FScriptInterface*>(ValuePtr);
		return MakeShared<FJsonValueString>(Value.GetObject() ? Value.GetObject()->GetPathName() : FString());
	}
	if (const FStructProperty* Struct = CastField<FStructProperty>(Property))
	{
		const FString Text = OpaqueText(Struct, ValuePtr);
		if (!Text.IsEmpty())
		{
			return MakeShared<FJsonValueString>(Text);
		}
		return MakeShared<FJsonValueObject>(StructToJson(Struct->Struct, ValuePtr));
	}
	if (const FArrayProperty* Array = CastField<FArrayProperty>(Property))
	{
		FScriptArrayHelper Helper(Array, ValuePtr);
		TArray<TSharedPtr<FJsonValue>> Out;
		Out.Reserve(FMath::Min(Helper.Num(), MaxItems + 1));
		for (int32 i = 0; i < Helper.Num() && i < MaxItems; ++i)
		{
			TSharedPtr<FJsonValue> Element = PropertyToJson(Array->Inner, Helper.GetRawPtr(i));
			Out.Add(Element.IsValid() ? Element : MakeShared<FJsonValueNull>());
		}
		if (Helper.Num() > MaxItems)
		{
			Out.Add(MakeShared<FJsonValueString>(Cut(Helper.Num())));
		}
		return MakeShared<FJsonValueArray>(Out);
	}
	if (const FSetProperty* Set = CastField<FSetProperty>(Property))
	{
		FScriptSetHelper Helper(Set, ValuePtr);
		TArray<TSharedPtr<FJsonValue>> Out;
		for (FScriptSetHelper::FIterator It(Helper); It && Out.Num() < MaxItems; ++It)
		{
			TSharedPtr<FJsonValue> Element = PropertyToJson(Set->ElementProp, Helper.GetElementPtr(PLAYTEST_CONTAINER_INDEX(It)));
			Out.Add(Element.IsValid() ? Element : MakeShared<FJsonValueNull>());
		}
		if (Helper.Num() > MaxItems)
		{
			Out.Add(MakeShared<FJsonValueString>(Cut(Helper.Num())));
		}
		return MakeShared<FJsonValueArray>(Out);
	}
	if (const FMapProperty* Map = CastField<FMapProperty>(Property))
	{
		FScriptMapHelper Helper(Map, ValuePtr);
		TSharedRef<FJsonObject> Out = MakeShared<FJsonObject>();
		int32 Written = 0;
		for (FScriptMapHelper::FIterator It(Helper); It && Written < MaxItems; ++It, ++Written)
		{
			const FString Key = KeyText(Map->KeyProp, Helper.GetKeyPtr(PLAYTEST_CONTAINER_INDEX(It)));
			TSharedPtr<FJsonValue> Value = PropertyToJson(Map->ValueProp, Helper.GetValuePtr(PLAYTEST_CONTAINER_INDEX(It)));
			Out->SetField(Key, Value.IsValid() ? Value : MakeShared<FJsonValueNull>());
		}
		if (Helper.Num() > MaxItems)
		{
			FString Note = TEXT("...");
			while (Out->HasField(Note))
			{
				Note += TEXT('.');
			}
			Out->SetStringField(Note, Cut(Helper.Num()));
		}
		return MakeShared<FJsonValueObject>(Out);
	}
	FString Exported;
	Property->ExportTextItem_Direct(Exported, ValuePtr, nullptr, nullptr, PPF_None);
	return MakeShared<FJsonValueString>(Exported);
}

TSharedPtr<FJsonValue> PropertyInContainerToJson(const FProperty* Property, const void* ContainerPtr)
{
	if (Property->ArrayDim == 1)
	{
		return PropertyToJson(Property, Property->ContainerPtrToValuePtr<void>(ContainerPtr));
	}
	TArray<TSharedPtr<FJsonValue>> Out;
	for (int32 i = 0; i < Property->ArrayDim; ++i)
	{
		TSharedPtr<FJsonValue> Element = PropertyToJson(Property, Property->ContainerPtrToValuePtr<void>(ContainerPtr, i));
		Out.Add(Element.IsValid() ? Element : MakeShared<FJsonValueNull>());
	}
	return MakeShared<FJsonValueArray>(Out);
}

TSharedRef<FJsonObject> StructToJson(const UStruct* Struct, const void* ContainerPtr)
{
	TSharedRef<FJsonObject> Out = MakeShared<FJsonObject>();
	if (!Struct || !ContainerPtr)
	{
		return Out;
	}
	for (TFieldIterator<FProperty> It(Struct); It; ++It)
	{
		if (IsHidden(*It))
		{
			continue;
		}
		TSharedPtr<FJsonValue> Value = PropertyInContainerToJson(*It, ContainerPtr);
		if (Value.IsValid())
		{
			Out->SetField(It->GetAuthoredName(), Value);
		}
	}
	return Out;
}

FString OneSlash(const FString& Text)
{
	if (!Text.Contains(TEXT("//")))
	{
		return Text;
	}
	FString Out;
	Out.Reserve(Text.Len());
	for (const TCHAR C : Text)
	{
		const bool bRepeated = C == TEXT('/') && Out.EndsWith(TEXT("/"));
		if (!bRepeated || (Out.Len() > 1 && Out[Out.Len() - 2] == TEXT(':')))
		{
			Out.AppendChar(C);
		}
	}
	return Out;
}

namespace
{
	FString AssetPath(const FString& Path, bool bClass = false)
	{
		FString Clean = OneSlash(Path);
		// Accept Class'/Path.Obj' style references too
		int32 Quote = INDEX_NONE;
		if (Clean.FindChar(TEXT('\''), Quote) && Clean.EndsWith(TEXT("'")))
		{
			Clean = Clean.Mid(Quote + 1, Clean.Len() - Quote - 2);
		}
		if (Clean.StartsWith(TEXT("/")) && !Clean.Contains(TEXT(".")) && !Clean.Contains(TEXT(":")))
		{
			Clean += TEXT(".") + FPackageName::GetShortName(Clean) + (bClass ? TEXT("_C") : TEXT(""));
		}
		return Clean;
	}

	UObject* FindPlayed(const FString& Path)
	{
		UObject* Found = StaticFindObject(UObject::StaticClass(), nullptr, *Path);
		const UPlaytestSubsystem* Bridge = UPlaytestSubsystem::Get();
		const UWorld* Game = Bridge ? Bridge->GetGameWorld() : nullptr;
		const FWorldContext* Context = Game ? GEngine->GetWorldContextFromWorld(Game) : nullptr;
		const FString Full = Found ? Found->GetPathName() : Path;
		int32 Dot = INDEX_NONE;
		if (Context && Context->WorldType == EWorldType::PIE && Context->PIEInstance != INDEX_NONE
			&& Full.StartsWith(TEXT("/")) && Full.FindChar(TEXT('.'), Dot))
		{
			const FString Copy = UWorld::ConvertToPIEPackageName(Full.Left(Dot), Context->PIEInstance) + Full.Mid(Dot);
			if (UObject* Played = FitsName(Copy) ? StaticFindObject(UObject::StaticClass(), nullptr, *Copy) : nullptr)
			{
				return Played;
			}
		}
		const UWorld* World = Cast<UWorld>(Found);
		if (Found && !World)
		{
			World = Found->GetTypedOuter<UWorld>();
		}
		return World && World->WorldType == EWorldType::Editor ? nullptr : Found;
	}

	UObject* FindOrLoad(const FString& Path)
	{
		UObject* Found = FindPlayed(Path);
		if (!Found && Path.StartsWith(TEXT("/")) && !Path.Contains(TEXT(":")))
		{
			const UObject* Loaded = StaticLoadObject(UObject::StaticClass(), nullptr, *Path, nullptr, LOAD_NoWarn | LOAD_Quiet);
			Found = Loaded ? FindPlayed(Loaded->GetPathName()) : nullptr;
		}
		return Found;
	}

	// The text can name an object, which the import loads, and its quoted strings may write a slash as an escape.
	bool ImportText(const FProperty* Property, void* ValuePtr, const FString& Text)
	{
		const FString Clean = OneSlash(Text);
		if (!FitsName(Clean))
		{
			return false;
		}
		for (int32 i = 0; i < Clean.Len(); ++i)
		{
			FString Quoted;
			if (Clean[i] == TEXT('"') && FParse::QuotedString(*Clean + i, Quoted) && Quoted != OneSlash(Quoted))
			{
				return false;
			}
		}
		return Property->ImportText_Direct(*Clean, ValuePtr, nullptr, PPF_None, GLog) != nullptr;
	}

	bool BoolOf(const TSharedPtr<FJsonValue>& Json, bool& bOut)
	{
		static const TMap<FString, bool> Words = {
			{TEXT("true"), true}, {TEXT("yes"), true}, {TEXT("on"), true}, {TEXT("1"), true},
			{TEXT("false"), false}, {TEXT("no"), false}, {TEXT("off"), false}, {TEXT("0"), false},
		};
		FString Text;
		const bool* Word = Json->TryGetString(Text) ? Words.Find(Text) : nullptr;
		bOut = Word && *Word;
		return Word != nullptr;
	}
}

UObject* ResolveObject(const FString& Path)
{
	const FString Clean = OneSlash(Path);
	if (Clean.IsEmpty() || Clean.EndsWith(TEXT("/")) || Clean == TEXT("None") || !FitsName(Clean) || PlaytestRefusal::DataPath(Clean))
	{
		return nullptr;
	}
	const FString Full = AssetPath(Clean);
	const FString AsClass = AssetPath(Clean, true);
	if (!FitsName(AsClass))
	{
		return nullptr;
	}
	UObject* Found = FindOrLoad(Full);
	return Found || AsClass == Full ? Found : FindOrLoad(AsClass);
}

UClass* ResolveClass(const FString& Path)
{
	UClass* Class = Cast<UClass>(ResolveObject(Path));
	return Class || Path.EndsWith(TEXT("/")) ? Class : Cast<UClass>(ResolveObject(AssetPath(Path) + TEXT("_C")));
}

bool JsonToProperty(const FProperty* Property, void* ValuePtr, const TSharedPtr<FJsonValue>& Json, FString& OutError)
{
	if (!Json.IsValid())
	{
		OutError = FString::Printf(TEXT("no value for %s"), *Property->GetName());
		return false;
	}
	if (const FBoolProperty* Bool = CastField<FBoolProperty>(Property))
	{
		bool B = false;
		if (!BoolOf(Json, B))
		{
			OutError = FString::Printf(TEXT("%s: expected true or false, not %s"), *Property->GetName(), *Write(Json).Left(200));
			return false;
		}
		Bool->SetPropertyValue(ValuePtr, B);
		return true;
	}
	if (const FEnumProperty* EnumProp = CastField<FEnumProperty>(Property))
	{
		int64 Value = 0;
		if (!EnumValue(EnumProp->GetEnum(), Json, Value))
		{
			OutError = FString::Printf(TEXT("%s: unknown value for enum %s"), *Property->GetName(), *EnumProp->GetEnum()->GetName());
			return false;
		}
		EnumProp->GetUnderlyingProperty()->SetIntPropertyValue(ValuePtr, Value);
		return true;
	}
	if (const FByteProperty* Byte = CastField<FByteProperty>(Property))
	{
		if (Byte->Enum)
		{
			int64 Value = 0;
			if (!EnumValue(Byte->Enum, Json, Value))
			{
				OutError = FString::Printf(TEXT("%s: unknown value for enum %s"), *Property->GetName(), *Byte->Enum->GetName());
				return false;
			}
			Byte->SetPropertyValue(ValuePtr, (uint8)Value);
			return true;
		}
	}
	if (const FNumericProperty* Numeric = CastField<FNumericProperty>(Property))
	{
		double N = 0;
		FString S;
		if (!Json->TryGetNumber(N))
		{
			if (Json->TryGetString(S) && S.IsNumeric())
			{
				N = FCString::Atod(*S);
			}
			else
			{
				OutError = FString::Printf(TEXT("%s: expected a number"), *Property->GetName());
				return false;
			}
		}
		if (Numeric->IsFloatingPoint())
		{
			Numeric->SetFloatingPointPropertyValue(ValuePtr, N);
		}
		else
		{
			Numeric->SetIntPropertyValue(ValuePtr, (int64)N);
		}
		return true;
	}
	if (const FStrProperty* Str = CastField<FStrProperty>(Property))
	{
		FString Text;
		if (!TextOf(Json, Text))
		{
			OutError = FString::Printf(TEXT("%s: expected a string"), *Property->GetName());
			return false;
		}
		Str->SetPropertyValue(ValuePtr, Text);
		return true;
	}
	if (const FNameProperty* Name = CastField<FNameProperty>(Property))
	{
		FString Text;
		if (!TextOf(Json, Text))
		{
			OutError = FString::Printf(TEXT("%s: expected a name"), *Property->GetName());
			return false;
		}
		if (!FitsName(Text))
		{
			OutError = FString::Printf(TEXT("%s: a name has fewer than %d characters"), *Property->GetName(), NAME_SIZE);
			return false;
		}
		Name->SetPropertyValue(ValuePtr, FName(*OneSlash(Text)));
		return true;
	}
	if (const FTextProperty* TextProp = CastField<FTextProperty>(Property))
	{
		FString Text;
		if (!TextOf(Json, Text))
		{
			OutError = FString::Printf(TEXT("%s: expected a string"), *Property->GetName());
			return false;
		}
		TextProp->SetPropertyValue(ValuePtr, FText::FromString(Text));
		return true;
	}
	if (const FSoftObjectProperty* Soft = CastField<FSoftObjectProperty>(Property))
	{
		FString Path;
		if (!TextOf(Json, Path))
		{
			OutError = FString::Printf(TEXT("%s: expected an object path"), *Property->GetName());
			return false;
		}
		Path = AssetPath(Path, Property->IsA<FSoftClassProperty>());
		if (!FitsName(Path))
		{
			OutError = FString::Printf(TEXT("%s: an object path has fewer than %d characters"), *Property->GetName(), NAME_SIZE);
			return false;
		}
		*static_cast<FSoftObjectPtr*>(ValuePtr) = FSoftObjectPtr(FSoftObjectPath(Path));
		return true;
	}
	if (const FObjectPropertyBase* Obj = CastField<FObjectPropertyBase>(Property))
	{
		FString Path;
		if (Json->Type == EJson::Null)
		{
			Obj->SetObjectPropertyValue(ValuePtr, nullptr);
			return true;
		}
		if (!Json->TryGetString(Path))
		{
			OutError = FString::Printf(TEXT("%s: expected an object path"), *Property->GetName());
			return false;
		}
		UObject* Value = ResolveObject(Path);
		if (!Path.IsEmpty() && Path != TEXT("None") && !Value)
		{
			OutError = FString::Printf(TEXT("Object %s does not exist"), *Path);
			return false;
		}
		if (Value)
		{
			if (const FClassProperty* ClassProp = CastField<FClassProperty>(Property))
			{
				UClass* AsClass = ResolveClass(Path);
				if (!AsClass || (ClassProp->MetaClass && !AsClass->IsChildOf(ClassProp->MetaClass)))
				{
					OutError = FString::Printf(TEXT("%s: %s is not a suitable class"), *Property->GetName(), *Path);
					return false;
				}
				Value = AsClass;
			}
			else if (Obj->PropertyClass && !Value->IsA(Obj->PropertyClass))
			{
				OutError = FString::Printf(TEXT("%s: %s is not a %s"), *Property->GetName(), *Path, *Obj->PropertyClass->GetName());
				return false;
			}
		}
		Obj->SetObjectPropertyValue(ValuePtr, Value);
		return true;
	}
	if (const FInterfaceProperty* Interface = CastField<FInterfaceProperty>(Property))
	{
		FString Path;
		if (Json->Type != EJson::Null && !Json->TryGetString(Path))
		{
			OutError = FString::Printf(TEXT("%s: expected an object path"), *Property->GetName());
			return false;
		}
		UObject* Value = ResolveObject(Path);
		if (!Path.IsEmpty() && Path != TEXT("None") && !Value)
		{
			OutError = FString::Printf(TEXT("Object %s does not exist"), *Path);
			return false;
		}
		UClass* InterfaceClass = Interface->InterfaceClass;
		// ImplementsInterface, not GetInterfaceAddress: an interface implemented in a Blueprint has no native address, and
		// the Blueprint VM passes such an object with a null one. UInterface itself (an FScriptInterface) names no
		// interface to check, and ImplementsInterface is false for it on every class.
		if (Value && InterfaceClass && InterfaceClass != UInterface::StaticClass()
			&& !Value->GetClass()->ImplementsInterface(InterfaceClass))
		{
			OutError = FString::Printf(TEXT("%s: %s does not implement %s"), *Property->GetName(), *Path, *InterfaceClass->GetName());
			return false;
		}
		FScriptInterface& Target = *static_cast<FScriptInterface*>(ValuePtr);
		Target.SetObject(Value);
		Target.SetInterface(Value && InterfaceClass ? Value->GetInterfaceAddress(InterfaceClass) : nullptr);
		return true;
	}
	if (const FStructProperty* Struct = CastField<FStructProperty>(Property))
	{
		const TSharedPtr<FJsonObject>* Object = nullptr;
		if (Json->TryGetObject(Object) && Object && Object->IsValid())
		{
			// A struct without a field to set (Enhanced Input's FInputActionValue keeps its value in plain C++): a value
			// given for it would go unread, and the call made with zero (an injected input that does nothing)
			if ((*Object)->Values.Num() > 0 && !TFieldIterator<FProperty>(Struct->Struct))
			{
				OutError = FString::Printf(TEXT("%s: %s has no fields to set from here%s"), *Property->GetName(),
					*Struct->Struct->GetName(), Struct->Struct->GetFName() == TEXT("InputActionValue")
						? TEXT(": press or hold the action itself (game.Press / game.Hold with its path), or call InjectInputVectorForAction (a plain vector)")
						: TEXT(""));
				return false;
			}
			for (const TPair<FString, TSharedPtr<FJsonValue>>& Pair : (*Object)->Values)
			{
				FProperty* Field = FindProperty(Struct->Struct, Pair.Key);
				if (!Field)
				{
					continue;  // unknown fields are ignored, as a partial struct leaves the rest as it is
				}
				if (!JsonToProperty(Field, Field->ContainerPtrToValuePtr<void>(ValuePtr), Pair.Value, OutError))
				{
					return false;
				}
			}
			return true;
		}
		FString S;
		if (Json->TryGetString(S) && ImportText(Property, ValuePtr, S))
		{
			return true;
		}
		OutError = FString::Printf(TEXT("%s: expected an object for struct %s"), *Property->GetName(), *Struct->Struct->GetName());
		return false;
	}
	if (const FArrayProperty* Array = CastField<FArrayProperty>(Property))
	{
		const TArray<TSharedPtr<FJsonValue>>* Items = nullptr;
		if (!Json->TryGetArray(Items))
		{
			OutError = FString::Printf(TEXT("%s: expected a list"), *Property->GetName());
			return false;
		}
		FScriptArrayHelper Helper(Array, ValuePtr);
		Helper.Resize(Items->Num());
		for (int32 i = 0; i < Items->Num(); ++i)
		{
			if (!JsonToProperty(Array->Inner, Helper.GetRawPtr(i), (*Items)[i], OutError))
			{
				return false;
			}
		}
		return true;
	}
	if (const FSetProperty* Set = CastField<FSetProperty>(Property))
	{
		const TArray<TSharedPtr<FJsonValue>>* Items = nullptr;
		if (!Json->TryGetArray(Items))
		{
			OutError = FString::Printf(TEXT("%s: expected a list"), *Property->GetName());
			return false;
		}
		FScriptSetHelper Helper(Set, ValuePtr);
		Helper.EmptyElements();
		for (const TSharedPtr<FJsonValue>& Item : *Items)
		{
			const int32 Index = Helper.AddDefaultValue_Invalid_NeedsRehash();
			if (!JsonToProperty(Set->ElementProp, Helper.GetElementPtr(Index), Item, OutError))
			{
				return false;
			}
		}
		Helper.Rehash();
		return true;
	}
	if (const FMapProperty* Map = CastField<FMapProperty>(Property))
	{
		const TSharedPtr<FJsonObject>* Object = nullptr;
		if (!Json->TryGetObject(Object) || !Object)
		{
			OutError = FString::Printf(TEXT("%s: expected an object"), *Property->GetName());
			return false;
		}
		FScriptMapHelper Helper(Map, ValuePtr);
		Helper.EmptyValues();
		for (const TPair<FString, TSharedPtr<FJsonValue>>& Pair : (*Object)->Values)
		{
			const int32 Index = Helper.AddDefaultValue_Invalid_NeedsRehash();
			if (!JsonToProperty(Map->KeyProp, Helper.GetKeyPtr(Index), MakeShared<FJsonValueString>(Pair.Key), OutError)
				|| !JsonToProperty(Map->ValueProp, Helper.GetValuePtr(Index), Pair.Value, OutError))
			{
				return false;
			}
		}
		Helper.Rehash();
		return true;
	}
	FString S;
	if (Json->TryGetString(S) && ImportText(Property, ValuePtr, S))
	{
		return true;
	}
	OutError = FString::Printf(TEXT("%s: can't set a value of type %s"), *Property->GetName(), *Property->GetCPPType());
	return false;
}

FString Write(const TSharedPtr<FJsonValue>& Value)
{
	FString Out;
	WriteValue(Out, Value);
	return Out;
}

FString Write(const TSharedRef<FJsonObject>& Object)
{
	FString Out;
	WriteObject(Out, Object);
	return Out;
}

TSharedPtr<FJsonObject> Parse(const FString& Text)
{
	TSharedPtr<FJsonObject> Out;
	TSharedRef<TJsonReader<>> Reader = TJsonReaderFactory<>::Create(Text);
	if (!FJsonSerializer::Deserialize(Reader, Out))
	{
		return nullptr;
	}
	return Out;
}
}
