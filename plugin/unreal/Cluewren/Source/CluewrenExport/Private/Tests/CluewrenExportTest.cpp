#include "Misc/AutomationTest.h"

#if WITH_DEV_AUTOMATION_TESTS

#include "../CluewrenExportInternal.h"
#include "GameFramework/CharacterMovementComponent.h"
#include "UObject/Package.h"

IMPLEMENT_SIMPLE_AUTOMATION_TEST(FCluewrenExportLinesTest, "Cluewren.Export.Lines",
	EAutomationTestFlags::EditorContext | EAutomationTestFlags::EngineFilter)

bool FCluewrenExportLinesTest::RunTest(const FString& Parameters)
{
	using namespace CluewrenExport;
	TestEqual(TEXT("an actor with a label of its own"), ActorTitle(TEXT("Cellar door"), TEXT("BP_Door_C_3")), FString(TEXT("Cellar door (BP_Door_C_3)")));
	TestEqual(TEXT("a label like the name"), ActorTitle(TEXT("BP_Door_C_3"), TEXT("BP_Door_C_3")), FString(TEXT("BP_Door_C_3")));
	TestEqual(TEXT("no label"), ActorTitle(FString(), TEXT("BP_Door_C_3")), FString(TEXT("BP_Door_C_3")));

	UCharacterMovementComponent* Movement = NewObject<UCharacterMovementComponent>(GetTransientPackage());
	FNavAgentProperties& Agent = Movement->GetNavAgentPropertiesRef();
	Agent.bCanCrouch = !Agent.bCanCrouch;
	Agent.bCanJump = !Agent.bCanJump;
	Agent.bCanWalk = !Agent.bCanWalk;
	Agent.bCanSwim = !Agent.bCanSwim;
	Agent.bCanFly = !Agent.bCanFly;
	Agent.AgentRadius += 10.f;
	Agent.AgentHeight += 10.f;
	Agent.AgentStepHeight += 10.f;
	TArray<FString> Lines;
	DiffProps(Movement, GetDefault<UCharacterMovementComponent>(), Lines, FDiffOptions());
	TestEqual(TEXT("the changed fields of a struct: ") + FString::Join(Lines, TEXT(" | ")),
		Lines.FilterByPredicate([](const FString& Line) { return Line.StartsWith(TEXT("NavAgentProps.")); }).Num(), 6);
	TestTrue(TEXT("says how many it leaves out"), Lines.Num() > 0 && Lines.Last() == TEXT("(+2 more)"));
	return true;
}

#endif
