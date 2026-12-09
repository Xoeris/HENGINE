// Export macro for the Aetheris render engine, shared by every aetheris header.
//   building HENGINEAetheris.dll   -> AETHERIS_BUILD  : dllexport
//   a program that links the DLL               -> AETHERIS_SHARED : dllimport (the viewport)
//   neither (Linux / macOS, where the engine is compiled straight into the viewport library) : nothing
#pragma once

#if defined(_WIN32) && defined(AETHERIS_BUILD)
#  define AETHERIS_API __declspec(dllexport)
#elif defined(_WIN32) && defined(AETHERIS_SHARED)
#  define AETHERIS_API __declspec(dllimport)
#else
#  define AETHERIS_API
#endif
