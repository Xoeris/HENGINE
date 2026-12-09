// Export macro for the Volcane render engine, shared by every volcane header.
//   building HENGINEVolcane.dll   -> VOLCANE_BUILD  : dllexport
//   a program that links the DLL               -> VOLCANE_SHARED : dllimport (the viewport)
//   neither (Linux / macOS, where the engine is compiled straight into the viewport library) : nothing
#pragma once

#if defined(_WIN32) && defined(VOLCANE_BUILD)
#  define VOLCANE_API __declspec(dllexport)
#elif defined(_WIN32) && defined(VOLCANE_SHARED)
#  define VOLCANE_API __declspec(dllimport)
#else
#  define VOLCANE_API
#endif
