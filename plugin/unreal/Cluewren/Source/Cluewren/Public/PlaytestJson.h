// Modified by Crane Valley: renamed for Cluewren.
// Reflection <-> JSON in Remote Control's value format, plus a JSON writer that prints whole numbers
// without a decimal point (as Remote Control does), so the brain sees the same values either way.

#pragma once

#include "CoreMinimal.h"
#include "Dom/JsonObject.h"
#include "Dom/JsonValue.h"

class FProperty;
class UObject;
class UStruct;

namespace PlaytestJson
{
	/** A property value as JSON: numbers, booleans, strings, references as path names ("" for none),
	 *  enums as display names, structs as objects keyed by field name, arrays and sets as lists, maps as
	 *  objects. Returns nullptr for values that aren't reported (multicast delegates). */
	CLUEWREN_API TSharedPtr<FJsonValue> PropertyToJson(const FProperty* Property, const void* ValuePtr);

	/** Every element of a property (fixed-size C arrays become lists). ContainerPtr is the object or struct. */
	CLUEWREN_API TSharedPtr<FJsonValue> PropertyInContainerToJson(const FProperty* Property, const void* ContainerPtr);

	/** Set a property value from JSON. Enums accept display names, authored names or numbers; references
	 *  accept any path StaticFindObject or LoadObject resolves. */
	CLUEWREN_API bool JsonToProperty(const FProperty* Property, void* ValuePtr, const TSharedPtr<FJsonValue>& Json, FString& OutError);

	/** All reported properties of an object or struct: authored name -> value. */
	CLUEWREN_API TSharedRef<FJsonObject> StructToJson(const UStruct* Struct, const void* ContainerPtr);

	/** A property of a struct by name (authored or internal, case-insensitive). */
	CLUEWREN_API FProperty* FindProperty(const UStruct* Struct, const FString& Name);

	/** Whether a property is left out of reads. */
	CLUEWREN_API bool IsHidden(const FProperty* Property);

	/** A number value, rounded to float precision when it came from a float. */
	CLUEWREN_API TSharedRef<FJsonValue> Number(double Value, bool bFromFloat = false);

	/** A string, number or boolean value as its text, null as "". False for a list or an object: FJsonValue::AsString
	 *  logs a LogJson error for those, which the log capture reports as an error of the game's. */
	CLUEWREN_API bool TextOf(const TSharedPtr<FJsonValue>& Json, FString& OutText);

	/** Whether the engine can make a name of a text, or of any part of it: it stops with a check on an FName of NAME_SIZE
	 *  characters or more, so no longer text from the brain is looked up as a name or a path, or imported as a value. */
	CLUEWREN_API bool FitsName(const FString& Text);

	/** Find an object by path (StaticFindObject, then LoadObject). */
	CLUEWREN_API UObject* ResolveObject(const FString& Path);

	CLUEWREN_API FString Write(const TSharedPtr<FJsonValue>& Value);
	CLUEWREN_API FString Write(const TSharedRef<FJsonObject>& Object);
	CLUEWREN_API TSharedPtr<FJsonObject> Parse(const FString& Text);
}
