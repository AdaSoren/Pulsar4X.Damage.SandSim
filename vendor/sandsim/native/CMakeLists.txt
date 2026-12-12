cmake_minimum_required(VERSION 3.16)
project(sandsim_c C)

# Optimised by default (the solver is only useful optimised).
if(NOT CMAKE_BUILD_TYPE)
  set(CMAKE_BUILD_TYPE Release CACHE STRING "" FORCE)
endif()

set(CMAKE_C_STANDARD 17)
set(CMAKE_C_STANDARD_REQUIRED ON)
set(CMAKE_C_VISIBILITY_PRESET hidden)
set(CMAKE_POSITION_INDEPENDENT_CODE ON)

option(SS_NATIVE "Tune for this CPU (-march=native)" ON)
# Used when SS_NATIVE is OFF: a portable baseline for a distributable build, e.g. x86-64-v2 (SSE4.2) or x86-64-v3 (AVX2).
# No FMA contraction and no -ffast-math, so the arithmetic (and the results) do not depend on it.
set(SS_MARCH "" CACHE STRING "-march value when SS_NATIVE is OFF (empty: the compiler's default)")
option(SS_OPENMP "Use OpenMP threads" ON)
# Distributable build: the compiler run-time is not taken from the build machine. Windows (MinGW): libgcc, libgomp and winpthreads are linked
# in, so sandsim_c.dll imports only system DLLs. Linux: libgcc is linked in; libgomp.so.1 is shipped beside the library.
option(SS_STATIC_RUNTIME "Link the compiler run-time (libgcc, libgomp, winpthreads) into the library" OFF)

# Exactness: no -ffast-math, no FMA contraction. The kernels reproduce the C# float arithmetic operation by
# operation (README "Determinism"); contraction or reassociation would change the last bits.
set(SS_FLAGS -O3 -ffp-contract=off -fno-math-errno -fno-trapping-math -Wall -Wextra -Wno-unused-parameter)
if(SS_NATIVE)
  list(APPEND SS_FLAGS -march=native)
elseif(SS_MARCH)
  list(APPEND SS_FLAGS -march=${SS_MARCH})
endif()

add_library(sandsim_c SHARED
  src/misc.c
  src/thermal.c
  src/loose.c
  src/gas_faces.c
  src/gas_cells.c
  src/contacts.c
  src/solve.c
  src/health.c
  src/dust.c
)
target_include_directories(sandsim_c PUBLIC include)
target_compile_options(sandsim_c PRIVATE ${SS_FLAGS})
string(REPLACE ";" " " SS_FLAGS_STR "${SS_FLAGS}")
target_compile_definitions(sandsim_c PRIVATE SS_BUILD_FLAGS="${SS_FLAGS_STR}")
target_link_libraries(sandsim_c PRIVATE m)
if(SS_OPENMP)
  find_package(OpenMP REQUIRED)
  target_link_libraries(sandsim_c PRIVATE OpenMP::OpenMP_C)
endif()

if(WIN32)
  # sandsim_c.dll (not libsandsim_c.dll), the name the .NET side looks for.
  set_target_properties(sandsim_c PROPERTIES PREFIX "")
endif()
if(SS_STATIC_RUNTIME)
  if(WIN32)
    target_link_options(sandsim_c PRIVATE -static -static-libgcc)
    if(SS_OPENMP)
      # The static libgomp (and winpthreads) ahead of the import library that -fopenmp names: once every symbol is
      # resolved from the archives, the DLL has no import entry for libgomp-1.dll or libwinpthread-1.dll.
      target_link_libraries(sandsim_c PRIVATE -Wl,-Bstatic gomp winpthread -Wl,-Bdynamic)
    endif()
  elseif(CMAKE_C_COMPILER_ID STREQUAL "GNU")
    # Linux: libgcc is linked in. libgomp stays a shared library (the distributions' libgomp.a is not position-independent,
    # so it cannot go into a .so); the library looks for libgomp.so.1 beside itself first ($ORIGIN), so a copy shipped
    # next to it is used and none is needed on the system.
    target_link_options(sandsim_c PRIVATE -static-libgcc)
    set_target_properties(sandsim_c PROPERTIES BUILD_RPATH "$ORIGIN" SKIP_BUILD_RPATH OFF)
  endif()
endif()

# Fast C unit tests (no .NET): ctest -L fast
enable_testing()
add_executable(test_kernels tests/test_kernels.c)
target_link_libraries(test_kernels PRIVATE sandsim_c m)
target_compile_options(test_kernels PRIVATE -O2 -Wall)
add_test(NAME c_kernels COMMAND test_kernels)
set_tests_properties(c_kernels PROPERTIES LABELS "fast")
