#include "CluewrenEditorNotes.h"

#include "Curves/CurveFloat.h"
#include "Engine/World.h"
#include "FileHelpers.h"
#include "HAL/FileManager.h"
#include "Interfaces/IPluginManager.h"
#include "Misc/AutomationTest.h"
#include "Misc/FileHelper.h"
#include "Misc/Paths.h"
#include "Modules/ModuleManager.h"
#include "UObject/Package.h"

namespace
{
	constexpr int32 MostNames = 10;

	FString Listed(const TArray<FString>& Names)
	{
		const int32 More = Names.Num() - MostNames;
		const FString Shown = FString::Join(TArray<FString>(Names.GetData(), FMath::Min(Names.Num(), MostNames)), TEXT(", "));
		return More > 0 ? FString::Printf(TEXT("%s and %d more"), *Shown, More) : Shown;
	}

	TArray<FString> Unsaved()
	{
		TArray<UPackage*> Packages;
		FEditorFileUtils::GetDirtyWorldPackages(Packages);
		FEditorFileUtils::GetDirtyContentPackages(Packages);
		TArray<FString> Names;
		for (const UPackage* Package : Packages)
		{
			const UObject* Asset = Package->FindAssetInPackage();
			const UWorld* Level = Asset ? Asset->GetTypedOuter<UWorld>() : nullptr;
			Names.AddUnique((Level ? Level->GetPackage() : Package)->GetName());
		}
		Names.Sort();
		return Names;
	}

	TArray<FString> Outdated(const TArray<FString>& Sources, TFunctionRef<TOptional<FDateTime>(const FString&)> Compiled)
	{
		static const TSet<FString> Code = {TEXT("h"), TEXT("hpp"), TEXT("inl"), TEXT("c"), TEXT("cc"), TEXT("cpp")};
		TMap<FString, FString> Modules;
		TArray<TPair<FString, FDateTime>> Files;
		for (const FString& Source : Sources)
		{
			IFileManager::Get().IterateDirectoryStatRecursively(*Source, [&Modules, &Files](const TCHAR* Name, const FFileStatData& Stat)
			{
				const FString File(Name);
				if (File.EndsWith(TEXT(".Build.cs")))
				{
					Modules.Add(FPaths::GetPath(File), FPaths::GetBaseFilename(FPaths::GetBaseFilename(File)));
				}
				else if (!Stat.bIsDirectory && Code.Contains(FPaths::GetExtension(File).ToLower()))
				{
					Files.Emplace(File, Stat.ModificationTime);
				}
				return true;
			});
		}
		TArray<FString> Out;
		for (const TPair<FString, FString>& Module : Modules)
		{
			const TOptional<FDateTime> Built = Compiled(Module.Value);
			const TPair<FString, FDateTime>* Newer = !Built.IsSet() ? nullptr
				: Files.FindByPredicate([&Module, &Built](const TPair<FString, FDateTime>& File)
				{
					return File.Value > Built.GetValue() && File.Key.StartsWith(Module.Key + TEXT("/"));
				});
			if (Newer)
			{
				Out.Add(FString::Printf(TEXT("%s (%s)"), *Module.Value, *FPaths::GetCleanFilename(Newer->Key)));
			}
		}
		Out.Sort();
		return Out;
	}

	TArray<FString> OutdatedCode(const FDateTime& Reloaded)
	{
		TArray<FString> Sources = {FPaths::GameSourceDir()};
		for (const TSharedRef<IPlugin>& Plugin : IPluginManager::Get().GetEnabledPlugins())
		{
			if (Plugin->GetLoadedFrom() == EPluginLoadedFrom::Project && !Plugin->GetDescriptor().bInstalled && Plugin->GetName() != TEXT("Cluewren"))
			{
				Sources.Add(Plugin->GetBaseDir() / TEXT("Source"));
			}
		}
		return Outdated(Sources, [&Reloaded](const FString& Module) -> TOptional<FDateTime>
		{
			const FModuleManager& Modules = FModuleManager::Get();
			const FDateTime Built = Modules.IsModuleLoaded(*Module) ? IFileManager::Get().GetTimeStamp(*Modules.GetModuleFilename(*Module)) : FDateTime::MinValue();
			return Built == FDateTime::MinValue() ? TOptional<FDateTime>() : FMath::Max(Built, Reloaded);
		});
	}
}

TArray<FString> CluewrenSessionNotes(const FDateTime& Reloaded)
{
	TArray<FString> Notes;
	const TArray<FString> Assets = Unsaved();
	if (Assets.Num() > 0)
	{
		Notes.Add(TEXT("Not saved, so what the run uses of them is as it is in the editor, and the export shows the saved state: ") + Listed(Assets));
	}
	const TArray<FString> Modules = OutdatedCode(Reloaded);
	if (Modules.Num() > 0)
	{
		Notes.Add(TEXT("The C++ that plays may be older than the source files. Compile it with Live Coding (Ctrl+Alt+F11), or close the ")
			TEXT("editor and build, then start a new run. Modules with newer files: ") + Listed(Modules));
	}
	return Notes;
}

#if WITH_DEV_AUTOMATION_TESTS
IMPLEMENT_SIMPLE_AUTOMATION_TEST(FCluewrenNotesTest, "Cluewren.Session.Notes",
	EAutomationTestFlags::EditorContext | EAutomationTestFlags::EngineFilter)

bool FCluewrenNotesTest::RunTest(const FString& Parameters)
{
	UPackage* Package = CreatePackage(TEXT("/Game/CluewrenNotes/C_Changed"));
	UCurveFloat* Curve = NewObject<UCurveFloat>(Package, TEXT("C_Changed"), RF_Public | RF_Standalone);
	Package->SetDirtyFlag(true);
	const auto Said = [](const FString& Part)
	{
		return CluewrenSessionNotes(FDateTime::MinValue()).ContainsByPredicate([&Part](const FString& Note) { return Note.Contains(Part); });
	};
	TestTrue(TEXT("an unsaved asset is named"), Said(Package->GetName()));
	Package->SetDirtyFlag(false);
	TestFalse(TEXT("a saved one isn't"), Said(Package->GetName()));
	Curve->ClearFlags(RF_Public | RF_Standalone);
	Curve->MarkAsGarbage();

	TArray<FString> Many;
	for (int32 i = 1; i <= 12; ++i)
	{
		Many.Add(FString::Printf(TEXT("A%d"), i));
	}
	TestEqual(TEXT("twelve names"), Listed(Many), FString(TEXT("A1, A2, A3, A4, A5, A6, A7, A8, A9, A10 and 2 more")));

	const FString Folder = FPaths::ConvertRelativePathToFull(FPaths::ProjectIntermediateDir() / TEXT("CluewrenNotes"));
	const FDateTime Built(2026, 1, 2);
	const auto Write = [&Folder](const TCHAR* Name, const FDateTime& Time)
	{
		const FString File = Folder / Name;
		return FFileHelper::SaveStringToFile(FString(), *File) && IFileManager::Get().SetTimeStamp(*File, Time);
	};
	TestTrue(TEXT("the source files are written"), Write(TEXT("Doors/Doors.Build.cs"), Built + FTimespan::FromDays(9))
		&& Write(TEXT("Doors/Private/Door.cpp"), Built + FTimespan::FromHours(1)) && Write(TEXT("Doors/Notes.txt"), Built + FTimespan::FromDays(9))
		&& Write(TEXT("Walls/Walls.Build.cs"), Built) && Write(TEXT("Walls/Wall.cpp"), Built - FTimespan::FromHours(1))
		&& Write(TEXT("Unloaded/Unloaded.Build.cs"), Built) && Write(TEXT("Unloaded/Unloaded.cpp"), Built + FTimespan::FromDays(9)));
	const auto Older = [&Folder](const FDateTime& Compiled)
	{
		return FString::Join(Outdated({Folder}, [&Compiled](const FString& Module)
		{
			return Module == TEXT("Unloaded") ? TOptional<FDateTime>() : TOptional<FDateTime>(Compiled);
		}), TEXT(", "));
	};
	TestEqual(TEXT("a source file newer than its module"), Older(Built), FString(TEXT("Doors (Door.cpp)")));
	TestEqual(TEXT("once a patch is newer"), Older(Built + FTimespan::FromHours(2)), FString());
	IFileManager::Get().DeleteDirectory(*Folder, false, true);
	return true;
}
#endif
