# Micro items: arms interleaved in one process (time only: this host exposes no CPU counters)

Per arm: the median of the per-block ratio arm / Control, with the 10th to 90th percentile in brackets. Below 1 is less than Control. Per-operation absolute medians follow the ratios. Bytes are the process's.

Verdict, on time: faster or slower when ahead (behind) in at least 90% of the blocks by a median of at least 5% or twice the A/A arm's (ControlAgain) median distance from 1, whichever is larger. Every arm runs in the same process, so a process's speed mode and the host's drift fall on all of them alike.

## P01_PublishStateMachine InFlight=1 Pending=False (flowing-context process)

Source: `results/interleaved/launch-1-flowing.csv`, 40 blocks.

| Arm | Time ratio | ns/op | B/op | Verdict |
| --- | --- | --- | --- | --- |
| Control | 1 | 23.0 | 0.0 |  |
| PromiseFlowingContext | 1.001 (0.999 to 1.008) | 23.0 | 0.0 | no difference shown (+0.1%, ahead in 30% of blocks; needs 5.0%, no A/A arm) |

## P01_PublishStateMachine InFlight=1 Pending=False

Source: `results/interleaved/launch-1.csv`, 40 blocks.

| Arm | Time ratio | ns/op | B/op | Verdict |
| --- | --- | --- | --- | --- |
| Control | 1 | 21.6 | 0.0 |  |
| ControlAgain | 1.061 (1.057 to 1.067) | 23.0 | 0.0 |  |
| AsyncPromise | 0.969 (0.961 to 1.001) | 21.0 | 0.0 | no difference shown (-3.1%, ahead in 85% of blocks; needs 12.3%) |
| DefaultValueTask | 0.986 (0.983 to 0.998) | 21.3 | 0.0 | no difference shown (-1.4%, ahead in 92% of blocks; needs 12.3%) |
| PlainTask | 0.885 (0.882 to 0.890) | 19.2 | 0.0 | no difference shown (-11.5%, ahead in 100% of blocks; needs 12.3%) |
| PromiseAsValueTask | 1.001 (0.994 to 1.004) | 21.6 | 0.0 | no difference shown (+0.1%, ahead in 38% of blocks; needs 12.3%) |

## P01_PublishStateMachine InFlight=1 Pending=False (flowing-context process)

Source: `results/interleaved/launch-2-flowing.csv`, 40 blocks.

| Arm | Time ratio | ns/op | B/op | Verdict |
| --- | --- | --- | --- | --- |
| Control | 1 | 22.9 | 0.0 |  |
| PromiseFlowingContext | 1.001 (0.997 to 1.006) | 23.0 | 0.0 | no difference shown (+0.1%, ahead in 38% of blocks; needs 5.0%, no A/A arm) |

## P01_PublishStateMachine InFlight=1 Pending=False

Source: `results/interleaved/launch-2.csv`, 40 blocks.

| Arm | Time ratio | ns/op | B/op | Verdict |
| --- | --- | --- | --- | --- |
| Control | 1 | 22.9 | 0.0 |  |
| ControlAgain | 0.935 (0.927 to 0.940) | 21.4 | 0.0 |  |
| AsyncPromise | 0.992 (0.982 to 0.996) | 22.7 | 0.0 | no difference shown (-0.8%, ahead in 90% of blocks; needs 13.0%) |
| DefaultValueTask | 0.935 (0.930 to 0.940) | 21.5 | 0.0 | no difference shown (-6.5%, ahead in 100% of blocks; needs 13.0%) |
| PlainTask | 0.818 (0.813 to 0.822) | 18.8 | 0.0 | faster (18.2%, ahead in 100% of blocks; needs 13.0%) |
| PromiseAsValueTask | 0.923 (0.913 to 0.928) | 21.2 | 0.0 | no difference shown (-7.7%, ahead in 100% of blocks; needs 13.0%) |

## P01_PublishStateMachine InFlight=1 Pending=False (flowing-context process)

Source: `results/interleaved/launch-3-flowing.csv`, 40 blocks.

| Arm | Time ratio | ns/op | B/op | Verdict |
| --- | --- | --- | --- | --- |
| Control | 1 | 22.9 | 0.0 |  |
| PromiseFlowingContext | 0.991 (0.987 to 1.001) | 22.8 | 0.0 | no difference shown (-0.9%, ahead in 88% of blocks; needs 5.0%, no A/A arm) |

## P01_PublishStateMachine InFlight=1 Pending=False

Source: `results/interleaved/launch-3.csv`, 40 blocks.

| Arm | Time ratio | ns/op | B/op | Verdict |
| --- | --- | --- | --- | --- |
| Control | 1 | 22.8 | 0.0 |  |
| ControlAgain | 0.998 (0.990 to 1.007) | 22.7 | 0.0 |  |
| AsyncPromise | 0.990 (0.981 to 0.994) | 22.6 | 0.0 | no difference shown (-1.0%, ahead in 95% of blocks; needs 5.0%) |
| DefaultValueTask | 0.946 (0.937 to 0.950) | 21.5 | 0.0 | faster (5.4%, ahead in 100% of blocks; needs 5.0%) |
| PlainTask | 0.825 (0.815 to 0.827) | 18.8 | 0.0 | faster (17.5%, ahead in 100% of blocks; needs 5.0%) |
| PromiseAsValueTask | 0.915 (0.904 to 0.917) | 20.8 | 0.0 | faster (8.5%, ahead in 100% of blocks; needs 5.0%) |

## P01_PublishStateMachine InFlight=1 Pending=True (flowing-context process)

Source: `results/interleaved/launch-1-flowing.csv`, 40 blocks.

| Arm | Time ratio | ns/op | B/op | Verdict |
| --- | --- | --- | --- | --- |
| Control | 1 | 45.1 | 0.0 |  |
| PromiseFlowingContext | 1.047 (1.039 to 1.076) | 47.3 | 0.0 | no difference shown (+4.7%, ahead in 0% of blocks; needs 5.0%, no A/A arm) |

## P01_PublishStateMachine InFlight=1 Pending=True

Source: `results/interleaved/launch-1.csv`, 40 blocks.

| Arm | Time ratio | ns/op | B/op | Verdict |
| --- | --- | --- | --- | --- |
| Control | 1 | 44.5 | 0.0 |  |
| ControlAgain | 1.020 (1.015 to 1.057) | 45.5 | 0.0 |  |
| AsyncPromise | 1.021 (0.990 to 1.025) | 45.4 | 0.0 | no difference shown (+2.1%, ahead in 18% of blocks; needs 5.0%) |
| DefaultValueTask | 1.154 (1.144 to 1.172) | 51.5 | 152.0 | slower (15.4%, behind in 100% of blocks; needs 5.0%) |
| PlainTask | 1.144 (1.125 to 1.154) | 51.0 | 152.0 | slower (14.4%, behind in 100% of blocks; needs 5.0%) |
| PromiseAsValueTask | 1.390 (1.363 to 1.412) | 61.8 | 0.0 | slower (39.0%, behind in 100% of blocks; needs 5.0%) |

## P01_PublishStateMachine InFlight=1 Pending=True (flowing-context process)

Source: `results/interleaved/launch-2-flowing.csv`, 40 blocks.

| Arm | Time ratio | ns/op | B/op | Verdict |
| --- | --- | --- | --- | --- |
| Control | 1 | 44.5 | 0.0 |  |
| PromiseFlowingContext | 1.082 (1.058 to 1.092) | 48.3 | 0.0 | slower (8.2%, behind in 100% of blocks; needs 5.0%, no A/A arm) |

## P01_PublishStateMachine InFlight=1 Pending=True

Source: `results/interleaved/launch-2.csv`, 40 blocks.

| Arm | Time ratio | ns/op | B/op | Verdict |
| --- | --- | --- | --- | --- |
| Control | 1 | 45.1 | 0.0 |  |
| ControlAgain | 1.015 (0.995 to 1.025) | 45.9 | 0.0 |  |
| AsyncPromise | 0.994 (0.987 to 1.004) | 44.8 | 0.0 | no difference shown (-0.6%, ahead in 82% of blocks; needs 5.0%) |
| DefaultValueTask | 1.148 (1.139 to 1.162) | 51.7 | 152.0 | slower (14.8%, behind in 100% of blocks; needs 5.0%) |
| PlainTask | 1.118 (1.104 to 1.182) | 50.5 | 152.0 | slower (11.8%, behind in 100% of blocks; needs 5.0%) |
| PromiseAsValueTask | 1.367 (1.358 to 1.378) | 61.6 | 0.0 | slower (36.7%, behind in 100% of blocks; needs 5.0%) |

## P01_PublishStateMachine InFlight=1 Pending=True (flowing-context process)

Source: `results/interleaved/launch-3-flowing.csv`, 40 blocks.

| Arm | Time ratio | ns/op | B/op | Verdict |
| --- | --- | --- | --- | --- |
| Control | 1 | 43.6 | 0.0 |  |
| PromiseFlowingContext | 1.129 (1.081 to 1.135) | 49.3 | 0.0 | slower (12.9%, behind in 100% of blocks; needs 5.0%, no A/A arm) |

## P01_PublishStateMachine InFlight=1 Pending=True

Source: `results/interleaved/launch-3.csv`, 40 blocks.

| Arm | Time ratio | ns/op | B/op | Verdict |
| --- | --- | --- | --- | --- |
| Control | 1 | 44.9 | 0.0 |  |
| ControlAgain | 1.033 (1.005 to 1.041) | 46.5 | 0.0 |  |
| AsyncPromise | 0.997 (0.985 to 1.009) | 44.7 | 0.0 | no difference shown (-0.3%, ahead in 72% of blocks; needs 6.7%) |
| DefaultValueTask | 1.157 (1.143 to 1.177) | 52.0 | 152.0 | slower (15.7%, behind in 100% of blocks; needs 6.7%) |
| PlainTask | 1.121 (1.107 to 1.192) | 50.4 | 152.0 | slower (12.1%, behind in 100% of blocks; needs 6.7%) |
| PromiseAsValueTask | 1.368 (1.354 to 1.387) | 61.5 | 0.0 | slower (36.8%, behind in 100% of blocks; needs 6.7%) |

## P01_PublishStateMachine InFlight=16 Pending=False (flowing-context process)

Source: `results/interleaved/launch-1-flowing.csv`, 40 blocks.

| Arm | Time ratio | ns/op | B/op | Verdict |
| --- | --- | --- | --- | --- |
| Control | 1 | 18.2 | 0.0 |  |
| PromiseFlowingContext | 0.993 (0.988 to 0.998) | 18.1 | 0.0 | no difference shown (-0.7%, ahead in 95% of blocks; needs 5.0%, no A/A arm) |

## P01_PublishStateMachine InFlight=16 Pending=False

Source: `results/interleaved/launch-1.csv`, 40 blocks.

| Arm | Time ratio | ns/op | B/op | Verdict |
| --- | --- | --- | --- | --- |
| Control | 1 | 17.9 | 0.0 |  |
| ControlAgain | 1.013 (1.009 to 1.029) | 18.1 | 0.0 |  |
| AsyncPromise | 0.983 (0.979 to 0.996) | 17.6 | 0.0 | no difference shown (-1.7%, ahead in 95% of blocks; needs 5.0%) |
| DefaultValueTask | 1.012 (1.008 to 1.015) | 18.1 | 0.0 | no difference shown (+1.2%, ahead in 2% of blocks; needs 5.0%) |
| PlainTask | 1.030 (1.024 to 1.032) | 18.4 | 0.0 | no difference shown (+3.0%, ahead in 0% of blocks; needs 5.0%) |
| PromiseAsValueTask | 1.087 (1.076 to 1.094) | 19.4 | 0.0 | slower (8.7%, behind in 100% of blocks; needs 5.0%) |

## P01_PublishStateMachine InFlight=16 Pending=False (flowing-context process)

Source: `results/interleaved/launch-2-flowing.csv`, 40 blocks.

| Arm | Time ratio | ns/op | B/op | Verdict |
| --- | --- | --- | --- | --- |
| Control | 1 | 18.4 | 0.0 |  |
| PromiseFlowingContext | 0.988 (0.981 to 0.995) | 18.1 | 0.0 | no difference shown (-1.2%, ahead in 100% of blocks; needs 5.0%, no A/A arm) |

## P01_PublishStateMachine InFlight=16 Pending=False

Source: `results/interleaved/launch-2.csv`, 40 blocks.

| Arm | Time ratio | ns/op | B/op | Verdict |
| --- | --- | --- | --- | --- |
| Control | 1 | 18.2 | 0.0 |  |
| ControlAgain | 0.996 (0.987 to 1.001) | 18.2 | 0.0 |  |
| AsyncPromise | 0.975 (0.972 to 0.981) | 17.8 | 0.0 | no difference shown (-2.5%, ahead in 98% of blocks; needs 5.0%) |
| DefaultValueTask | 0.981 (0.977 to 0.987) | 17.9 | 0.0 | no difference shown (-1.9%, ahead in 98% of blocks; needs 5.0%) |
| PlainTask | 1.031 (1.028 to 1.035) | 18.8 | 0.0 | no difference shown (+3.1%, ahead in 0% of blocks; needs 5.0%) |
| PromiseAsValueTask | 0.972 (0.967 to 0.975) | 17.7 | 0.0 | no difference shown (-2.8%, ahead in 100% of blocks; needs 5.0%) |

## P01_PublishStateMachine InFlight=16 Pending=False (flowing-context process)

Source: `results/interleaved/launch-3-flowing.csv`, 40 blocks.

| Arm | Time ratio | ns/op | B/op | Verdict |
| --- | --- | --- | --- | --- |
| Control | 1 | 18.3 | 0.0 |  |
| PromiseFlowingContext | 0.979 (0.972 to 0.982) | 17.9 | 0.0 | no difference shown (-2.1%, ahead in 95% of blocks; needs 5.0%, no A/A arm) |

## P01_PublishStateMachine InFlight=16 Pending=False

Source: `results/interleaved/launch-3.csv`, 40 blocks.

| Arm | Time ratio | ns/op | B/op | Verdict |
| --- | --- | --- | --- | --- |
| Control | 1 | 18.2 | 0.0 |  |
| ControlAgain | 0.994 (0.986 to 1.000) | 18.1 | 0.0 |  |
| AsyncPromise | 0.974 (0.967 to 0.982) | 17.7 | 0.0 | no difference shown (-2.6%, ahead in 100% of blocks; needs 5.0%) |
| DefaultValueTask | 0.984 (0.974 to 0.988) | 17.9 | 0.0 | no difference shown (-1.6%, ahead in 92% of blocks; needs 5.0%) |
| PlainTask | 1.037 (1.027 to 1.040) | 18.8 | 0.0 | no difference shown (+3.7%, ahead in 0% of blocks; needs 5.0%) |
| PromiseAsValueTask | 0.966 (0.957 to 0.977) | 17.5 | 0.0 | no difference shown (-3.4%, ahead in 100% of blocks; needs 5.0%) |

## P01_PublishStateMachine InFlight=16 Pending=True (flowing-context process)

Source: `results/interleaved/launch-1-flowing.csv`, 40 blocks.

| Arm | Time ratio | ns/op | B/op | Verdict |
| --- | --- | --- | --- | --- |
| Control | 1 | 51.6 | 133.0 |  |
| PromiseFlowingContext | 0.941 (0.930 to 0.952) | 48.6 | 0.0 | faster (5.9%, ahead in 100% of blocks; needs 5.0%, no A/A arm) |

## P01_PublishStateMachine InFlight=16 Pending=True

Source: `results/interleaved/launch-1.csv`, 40 blocks.

| Arm | Time ratio | ns/op | B/op | Verdict |
| --- | --- | --- | --- | --- |
| Control | 1 | 50.5 | 133.0 |  |
| ControlAgain | 0.991 (0.980 to 1.009) | 50.1 | 133.0 |  |
| AsyncPromise | 0.939 (0.925 to 0.957) | 47.3 | 0.0 | faster (6.1%, ahead in 100% of blocks; needs 5.0%) |
| DefaultValueTask | 1.012 (1.005 to 1.028) | 51.1 | 152.0 | no difference shown (+1.2%, ahead in 10% of blocks; needs 5.0%) |
| PlainTask | 1.013 (1.000 to 1.027) | 51.1 | 152.0 | no difference shown (+1.3%, ahead in 10% of blocks; needs 5.0%) |
| PromiseAsValueTask | 1.240 (1.224 to 1.256) | 62.7 | 0.0 | slower (24.0%, behind in 100% of blocks; needs 5.0%) |

## P01_PublishStateMachine InFlight=16 Pending=True (flowing-context process)

Source: `results/interleaved/launch-2-flowing.csv`, 40 blocks.

| Arm | Time ratio | ns/op | B/op | Verdict |
| --- | --- | --- | --- | --- |
| Control | 1 | 51.3 | 133.0 |  |
| PromiseFlowingContext | 0.948 (0.923 to 0.960) | 48.7 | 0.0 | faster (5.2%, ahead in 100% of blocks; needs 5.0%, no A/A arm) |

## P01_PublishStateMachine InFlight=16 Pending=True

Source: `results/interleaved/launch-2.csv`, 40 blocks.

| Arm | Time ratio | ns/op | B/op | Verdict |
| --- | --- | --- | --- | --- |
| Control | 1 | 51.0 | 133.0 |  |
| ControlAgain | 1.018 (0.921 to 1.140) | 52.3 | 133.0 |  |
| AsyncPromise | 0.940 (0.824 to 1.180) | 47.3 | 0.0 | no difference shown (-6.0%, ahead in 78% of blocks; needs 5.0%) |
| DefaultValueTask | 1.012 (0.930 to 1.121) | 51.6 | 152.0 | no difference shown (+1.2%, ahead in 28% of blocks; needs 5.0%) |
| PlainTask | 0.967 (0.857 to 1.015) | 49.2 | 152.0 | no difference shown (-3.3%, ahead in 88% of blocks; needs 5.0%) |
| PromiseAsValueTask | 1.239 (1.151 to 1.583) | 62.4 | 0.0 | slower (23.9%, behind in 95% of blocks; needs 5.0%) |

## P01_PublishStateMachine InFlight=16 Pending=True (flowing-context process)

Source: `results/interleaved/launch-3-flowing.csv`, 40 blocks.

| Arm | Time ratio | ns/op | B/op | Verdict |
| --- | --- | --- | --- | --- |
| Control | 1 | 50.1 | 133.0 |  |
| PromiseFlowingContext | 0.954 (0.937 to 0.963) | 47.9 | 0.0 | no difference shown (-4.6%, ahead in 100% of blocks; needs 5.0%, no A/A arm) |

## P01_PublishStateMachine InFlight=16 Pending=True

Source: `results/interleaved/launch-3.csv`, 40 blocks.

| Arm | Time ratio | ns/op | B/op | Verdict |
| --- | --- | --- | --- | --- |
| Control | 1 | 50.4 | 133.0 |  |
| ControlAgain | 1.019 (1.006 to 1.031) | 51.2 | 133.0 |  |
| AsyncPromise | 0.940 (0.925 to 0.946) | 47.3 | 0.0 | faster (6.0%, ahead in 100% of blocks; needs 5.0%) |
| DefaultValueTask | 1.011 (0.997 to 1.026) | 50.9 | 152.0 | no difference shown (+1.1%, ahead in 12% of blocks; needs 5.0%) |
| PlainTask | 0.974 (0.963 to 0.991) | 48.9 | 152.0 | no difference shown (-2.6%, ahead in 90% of blocks; needs 5.0%) |
| PromiseAsValueTask | 1.235 (1.213 to 1.242) | 62.1 | 0.0 | slower (23.5%, behind in 100% of blocks; needs 5.0%) |

## P01_PublishStateMachine InFlight=64 Pending=False (flowing-context process)

Source: `results/interleaved/launch-1-flowing.csv`, 40 blocks.

| Arm | Time ratio | ns/op | B/op | Verdict |
| --- | --- | --- | --- | --- |
| Control | 1 | 18.5 | 0.0 |  |
| PromiseFlowingContext | 0.996 (0.991 to 1.003) | 18.4 | 0.0 | no difference shown (-0.4%, ahead in 68% of blocks; needs 5.0%, no A/A arm) |

## P01_PublishStateMachine InFlight=64 Pending=False

Source: `results/interleaved/launch-1.csv`, 40 blocks.

| Arm | Time ratio | ns/op | B/op | Verdict |
| --- | --- | --- | --- | --- |
| Control | 1 | 19.1 | 0.0 |  |
| ControlAgain | 1.012 (1.001 to 1.027) | 19.3 | 0.0 |  |
| AsyncPromise | 0.978 (0.965 to 0.983) | 18.6 | 0.0 | no difference shown (-2.2%, ahead in 92% of blocks; needs 5.0%) |
| DefaultValueTask | 1.008 (0.991 to 1.013) | 19.2 | 0.0 | no difference shown (+0.8%, ahead in 18% of blocks; needs 5.0%) |
| PlainTask | 1.032 (1.018 to 1.042) | 19.7 | 0.0 | no difference shown (+3.2%, ahead in 5% of blocks; needs 5.0%) |
| PromiseAsValueTask | 1.047 (1.037 to 1.067) | 20.0 | 0.0 | no difference shown (+4.7%, ahead in 2% of blocks; needs 5.0%) |

## P01_PublishStateMachine InFlight=64 Pending=False (flowing-context process)

Source: `results/interleaved/launch-2-flowing.csv`, 40 blocks.

| Arm | Time ratio | ns/op | B/op | Verdict |
| --- | --- | --- | --- | --- |
| Control | 1 | 18.6 | 0.0 |  |
| PromiseFlowingContext | 0.995 (0.993 to 1.007) | 18.5 | 0.0 | no difference shown (-0.5%, ahead in 80% of blocks; needs 5.0%, no A/A arm) |

## P01_PublishStateMachine InFlight=64 Pending=False

Source: `results/interleaved/launch-2.csv`, 40 blocks.

| Arm | Time ratio | ns/op | B/op | Verdict |
| --- | --- | --- | --- | --- |
| Control | 1 | 18.4 | 0.0 |  |
| ControlAgain | 0.992 (0.986 to 0.994) | 18.3 | 0.0 |  |
| AsyncPromise | 0.979 (0.975 to 0.985) | 18.0 | 0.0 | no difference shown (-2.1%, ahead in 98% of blocks; needs 5.0%) |
| DefaultValueTask | 0.985 (0.978 to 0.990) | 18.1 | 0.0 | no difference shown (-1.5%, ahead in 95% of blocks; needs 5.0%) |
| PlainTask | 1.035 (1.032 to 1.045) | 19.0 | 0.0 | no difference shown (+3.5%, ahead in 0% of blocks; needs 5.0%) |
| PromiseAsValueTask | 0.974 (0.971 to 0.981) | 17.9 | 0.0 | no difference shown (-2.6%, ahead in 100% of blocks; needs 5.0%) |

## P01_PublishStateMachine InFlight=64 Pending=False (flowing-context process)

Source: `results/interleaved/launch-3-flowing.csv`, 40 blocks.

| Arm | Time ratio | ns/op | B/op | Verdict |
| --- | --- | --- | --- | --- |
| Control | 1 | 18.5 | 0.0 |  |
| PromiseFlowingContext | 0.978 (0.974 to 0.982) | 18.1 | 0.0 | no difference shown (-2.2%, ahead in 98% of blocks; needs 5.0%, no A/A arm) |

## P01_PublishStateMachine InFlight=64 Pending=False

Source: `results/interleaved/launch-3.csv`, 40 blocks.

| Arm | Time ratio | ns/op | B/op | Verdict |
| --- | --- | --- | --- | --- |
| Control | 1 | 18.5 | 0.0 |  |
| ControlAgain | 0.991 (0.980 to 0.996) | 18.3 | 0.0 |  |
| AsyncPromise | 0.975 (0.969 to 0.981) | 18.0 | 0.0 | no difference shown (-2.5%, ahead in 98% of blocks; needs 5.0%) |
| DefaultValueTask | 0.982 (0.974 to 0.986) | 18.1 | 0.0 | no difference shown (-1.8%, ahead in 95% of blocks; needs 5.0%) |
| PlainTask | 1.035 (1.026 to 1.049) | 19.1 | 0.0 | no difference shown (+3.5%, ahead in 0% of blocks; needs 5.0%) |
| PromiseAsValueTask | 0.959 (0.955 to 0.962) | 17.7 | 0.0 | no difference shown (-4.1%, ahead in 100% of blocks; needs 5.0%) |

## P01_PublishStateMachine InFlight=64 Pending=True (flowing-context process)

Source: `results/interleaved/launch-1-flowing.csv`, 40 blocks.

| Arm | Time ratio | ns/op | B/op | Verdict |
| --- | --- | --- | --- | --- |
| Control | 1 | 51.0 | 147.2 |  |
| PromiseFlowingContext | 0.952 (0.938 to 0.962) | 48.6 | 0.0 | no difference shown (-4.8%, ahead in 100% of blocks; needs 5.0%, no A/A arm) |

## P01_PublishStateMachine InFlight=64 Pending=True

Source: `results/interleaved/launch-1.csv`, 40 blocks.

| Arm | Time ratio | ns/op | B/op | Verdict |
| --- | --- | --- | --- | --- |
| Control | 1 | 53.4 | 147.2 |  |
| ControlAgain | 0.995 (0.952 to 1.053) | 52.8 | 147.2 |  |
| AsyncPromise | 0.894 (0.793 to 0.930) | 47.5 | 0.0 | faster (10.6%, ahead in 100% of blocks; needs 5.0%) |
| DefaultValueTask | 1.017 (0.984 to 1.080) | 54.7 | 152.0 | no difference shown (+1.7%, ahead in 28% of blocks; needs 5.0%) |
| PlainTask | 1.022 (0.993 to 1.065) | 54.5 | 152.0 | no difference shown (+2.2%, ahead in 22% of blocks; needs 5.0%) |
| PromiseAsValueTask | 1.182 (1.070 to 1.227) | 62.6 | 0.0 | slower (18.2%, behind in 98% of blocks; needs 5.0%) |

## P01_PublishStateMachine InFlight=64 Pending=True (flowing-context process)

Source: `results/interleaved/launch-2-flowing.csv`, 40 blocks.

| Arm | Time ratio | ns/op | B/op | Verdict |
| --- | --- | --- | --- | --- |
| Control | 1 | 64.8 | 147.2 |  |
| PromiseFlowingContext | 0.831 (0.775 to 0.958) | 52.2 | 0.0 | faster (16.9%, ahead in 95% of blocks; needs 5.0%, no A/A arm) |

## P01_PublishStateMachine InFlight=64 Pending=True

Source: `results/interleaved/launch-2.csv`, 40 blocks.

| Arm | Time ratio | ns/op | B/op | Verdict |
| --- | --- | --- | --- | --- |
| Control | 1 | 64.6 | 147.2 |  |
| ControlAgain | 1.008 (0.874 to 1.152) | 57.9 | 147.2 |  |
| AsyncPromise | 0.727 (0.712 to 0.938) | 46.9 | 0.0 | faster (27.3%, ahead in 100% of blocks; needs 5.0%) |
| DefaultValueTask | 0.987 (0.839 to 1.057) | 55.5 | 152.0 | no difference shown (-1.3%, ahead in 70% of blocks; needs 5.0%) |
| PlainTask | 0.872 (0.818 to 1.079) | 55.1 | 152.0 | no difference shown (-12.8%, ahead in 78% of blocks; needs 5.0%) |
| PromiseAsValueTask | 0.960 (0.941 to 1.237) | 61.9 | 0.0 | no difference shown (-4.0%, ahead in 52% of blocks; needs 5.0%) |

## P01_PublishStateMachine InFlight=64 Pending=True (flowing-context process)

Source: `results/interleaved/launch-3-flowing.csv`, 40 blocks.

| Arm | Time ratio | ns/op | B/op | Verdict |
| --- | --- | --- | --- | --- |
| Control | 1 | 49.9 | 147.2 |  |
| PromiseFlowingContext | 0.963 (0.956 to 0.981) | 48.0 | 0.0 | no difference shown (-3.7%, ahead in 100% of blocks; needs 5.0%, no A/A arm) |

## P01_PublishStateMachine InFlight=64 Pending=True

Source: `results/interleaved/launch-3.csv`, 40 blocks.

| Arm | Time ratio | ns/op | B/op | Verdict |
| --- | --- | --- | --- | --- |
| Control | 1 | 49.8 | 147.2 |  |
| ControlAgain | 1.027 (1.013 to 1.040) | 51.1 | 147.2 |  |
| AsyncPromise | 0.942 (0.922 to 0.946) | 46.8 | 0.0 | faster (5.8%, ahead in 100% of blocks; needs 5.5%) |
| DefaultValueTask | 1.014 (0.996 to 1.028) | 50.5 | 152.0 | no difference shown (+1.4%, ahead in 15% of blocks; needs 5.5%) |
| PlainTask | 0.983 (0.966 to 0.997) | 48.9 | 152.0 | no difference shown (-1.7%, ahead in 90% of blocks; needs 5.5%) |
| PromiseAsValueTask | 1.242 (1.210 to 1.257) | 61.8 | 0.0 | slower (24.2%, behind in 100% of blocks; needs 5.5%) |

## P02_PhaseDeadline -

Source: `results/interleaved/launch-1.csv`, 40 blocks.

| Arm | Time ratio | ns/op | B/op | Verdict |
| --- | --- | --- | --- | --- |
| Control | 1 | 38.4 | 0.0 |  |
| ControlAgain | 0.994 (0.987 to 1.006) | 38.1 | 0.0 |  |
| CancelationSourceToBcl | 10.821 (7.519 to 12.913) | 411.7 | 85.7 | slower (982.1%, behind in 100% of blocks; needs 5.0%) |
| ProtoTokenOnly | 4.053 (4.007 to 4.105) | 155.4 | 0.0 | slower (305.3%, behind in 100% of blocks; needs 5.0%) |

## P02_PhaseDeadline -

Source: `results/interleaved/launch-2.csv`, 40 blocks.

| Arm | Time ratio | ns/op | B/op | Verdict |
| --- | --- | --- | --- | --- |
| Control | 1 | 36.7 | 0.0 |  |
| ControlAgain | 0.992 (0.983 to 1.002) | 36.3 | 0.0 |  |
| CancelationSourceToBcl | 10.821 (7.371 to 12.929) | 395.6 | 85.7 | slower (982.1%, behind in 100% of blocks; needs 5.0%) |
| ProtoTokenOnly | 4.084 (4.050 to 4.110) | 149.4 | 0.0 | slower (308.4%, behind in 100% of blocks; needs 5.0%) |

## P02_PhaseDeadline -

Source: `results/interleaved/launch-3.csv`, 40 blocks.

| Arm | Time ratio | ns/op | B/op | Verdict |
| --- | --- | --- | --- | --- |
| Control | 1 | 36.2 | 0.0 |  |
| ControlAgain | 1.005 (0.991 to 1.014) | 36.4 | 0.0 |  |
| CancelationSourceToBcl | 11.259 (7.143 to 13.394) | 407.9 | 85.7 | slower (1025.9%, behind in 100% of blocks; needs 5.0%) |
| ProtoTokenOnly | 4.119 (4.075 to 4.149) | 149.4 | 0.0 | slower (311.9%, behind in 100% of blocks; needs 5.0%) |

## P03_PublisherLayers LockPending=False (flowing-context process)

Source: `results/interleaved/launch-1-flowing.csv`, 40 blocks.

| Arm | Time ratio | ns/op | B/op | Verdict |
| --- | --- | --- | --- | --- |
| Control | 1 | 95.4 | 280.0 |  |
| PromiseFlowingContext | 1.170 (1.151 to 1.178) | 111.6 | 0.0 | slower (17.0%, behind in 100% of blocks; needs 5.0%, no A/A arm) |

## P03_PublisherLayers LockPending=False

Source: `results/interleaved/launch-1.csv`, 40 blocks.

| Arm | Time ratio | ns/op | B/op | Verdict |
| --- | --- | --- | --- | --- |
| Control | 1 | 309.4 | 280.0 |  |
| ControlAgain | 1.005 (0.751 to 1.348) | 311.2 | 280.0 |  |
| PromiseInnerLayer | 1.024 (0.522 to 1.041) | 318.5 | 210.0 | no difference shown (+2.4%, ahead in 35% of blocks; needs 5.0%) |
| PromiseLayers | 0.335 (0.254 to 0.338) | 104.2 | 0.0 | faster (66.5%, ahead in 100% of blocks; needs 5.0%) |

## P03_PublisherLayers LockPending=False (flowing-context process)

Source: `results/interleaved/launch-2-flowing.csv`, 40 blocks.

| Arm | Time ratio | ns/op | B/op | Verdict |
| --- | --- | --- | --- | --- |
| Control | 1 | 96.1 | 280.0 |  |
| PromiseFlowingContext | 1.164 (1.124 to 1.170) | 111.8 | 0.0 | slower (16.4%, behind in 100% of blocks; needs 5.0%, no A/A arm) |

## P03_PublisherLayers LockPending=False

Source: `results/interleaved/launch-2.csv`, 40 blocks.

| Arm | Time ratio | ns/op | B/op | Verdict |
| --- | --- | --- | --- | --- |
| Control | 1 | 341.3 | 280.0 |  |
| ControlAgain | 0.998 (0.960 to 1.012) | 341.2 | 280.0 |  |
| PromiseInnerLayer | 0.977 (0.633 to 1.022) | 341.2 | 210.0 | no difference shown (-2.3%, ahead in 68% of blocks; needs 5.0%) |
| PromiseLayers | 0.304 (0.292 to 0.311) | 104.3 | 0.0 | faster (69.6%, ahead in 100% of blocks; needs 5.0%) |

## P03_PublisherLayers LockPending=False (flowing-context process)

Source: `results/interleaved/launch-3-flowing.csv`, 40 blocks.

| Arm | Time ratio | ns/op | B/op | Verdict |
| --- | --- | --- | --- | --- |
| Control | 1 | 94.9 | 280.0 |  |
| PromiseFlowingContext | 1.167 (1.155 to 1.174) | 110.8 | 0.0 | slower (16.7%, behind in 100% of blocks; needs 5.0%, no A/A arm) |

## P03_PublisherLayers LockPending=False

Source: `results/interleaved/launch-3.csv`, 40 blocks.

| Arm | Time ratio | ns/op | B/op | Verdict |
| --- | --- | --- | --- | --- |
| Control | 1 | 338.9 | 280.0 |  |
| ControlAgain | 1.001 (0.978 to 1.059) | 338.9 | 280.0 |  |
| PromiseInnerLayer | 0.992 (0.661 to 1.032) | 341.7 | 210.0 | no difference shown (-0.8%, ahead in 52% of blocks; needs 5.0%) |
| PromiseLayers | 0.307 (0.299 to 0.312) | 104.3 | 0.0 | faster (69.3%, ahead in 100% of blocks; needs 5.0%) |

## P03_PublisherLayers LockPending=True (flowing-context process)

Source: `results/interleaved/launch-1-flowing.csv`, 40 blocks.

| Arm | Time ratio | ns/op | B/op | Verdict |
| --- | --- | --- | --- | --- |
| Control | 1 | 119.8 | 280.0 |  |
| PromiseFlowingContext | 1.139 (1.023 to 1.145) | 136.4 | 0.0 | slower (13.9%, behind in 100% of blocks; needs 5.0%, no A/A arm) |

## P03_PublisherLayers LockPending=True

Source: `results/interleaved/launch-1.csv`, 40 blocks.

| Arm | Time ratio | ns/op | B/op | Verdict |
| --- | --- | --- | --- | --- |
| Control | 1 | 357.1 | 280.0 |  |
| ControlAgain | 1.003 (0.993 to 1.015) | 357.4 | 280.0 |  |
| PromiseInnerLayer | 0.688 (0.668 to 1.002) | 245.7 | 210.0 | no difference shown (-31.2%, ahead in 85% of blocks; needs 5.0%) |
| PromiseLayers | 0.357 (0.355 to 0.362) | 127.7 | 0.0 | faster (64.3%, ahead in 100% of blocks; needs 5.0%) |

## P03_PublisherLayers LockPending=True (flowing-context process)

Source: `results/interleaved/launch-2-flowing.csv`, 40 blocks.

| Arm | Time ratio | ns/op | B/op | Verdict |
| --- | --- | --- | --- | --- |
| Control | 1 | 120.6 | 280.0 |  |
| PromiseFlowingContext | 1.138 (1.112 to 1.142) | 137.0 | 0.0 | slower (13.8%, behind in 100% of blocks; needs 5.0%, no A/A arm) |

## P03_PublisherLayers LockPending=True

Source: `results/interleaved/launch-2.csv`, 40 blocks.

| Arm | Time ratio | ns/op | B/op | Verdict |
| --- | --- | --- | --- | --- |
| Control | 1 | 390.8 | 280.0 |  |
| ControlAgain | 0.999 (0.668 to 1.039) | 387.4 | 280.0 |  |
| PromiseInnerLayer | 0.689 (0.651 to 1.018) | 265.0 | 210.0 | no difference shown (-31.1%, ahead in 75% of blocks; needs 5.0%) |
| PromiseLayers | 0.321 (0.313 to 0.329) | 125.5 | 0.0 | faster (67.9%, ahead in 100% of blocks; needs 5.0%) |

## P03_PublisherLayers LockPending=True (flowing-context process)

Source: `results/interleaved/launch-3-flowing.csv`, 40 blocks.

| Arm | Time ratio | ns/op | B/op | Verdict |
| --- | --- | --- | --- | --- |
| Control | 1 | 118.8 | 280.0 |  |
| PromiseFlowingContext | 1.142 (1.111 to 1.148) | 135.5 | 0.0 | slower (14.2%, behind in 100% of blocks; needs 5.0%, no A/A arm) |

## P03_PublisherLayers LockPending=True

Source: `results/interleaved/launch-3.csv`, 40 blocks.

| Arm | Time ratio | ns/op | B/op | Verdict |
| --- | --- | --- | --- | --- |
| Control | 1 | 386.9 | 280.0 |  |
| ControlAgain | 0.875 (0.861 to 2.137) | 339.0 | 280.0 |  |
| PromiseInnerLayer | 0.809 (0.795 to 1.216) | 313.9 | 210.0 | no difference shown (-19.1%, ahead in 85% of blocks; needs 25.0%) |
| PromiseLayers | 0.324 (0.317 to 0.484) | 125.5 | 0.0 | faster (67.6%, ahead in 100% of blocks; needs 25.0%) |

## P04_CrossThreadCompletion InFlight=1 (flowing-context process)

Source: `results/interleaved/launch-1-flowing.csv`, 40 blocks.

| Arm | Time ratio | ns/op | B/op | Verdict |
| --- | --- | --- | --- | --- |
| Control | 1 | 297.8 | 0.0 |  |
| PromiseFlowingContext | 0.981 (0.764 to 1.096) | 285.0 | 0.0 | no difference shown (-1.9%, ahead in 55% of blocks; needs 5.0%, no A/A arm) |

## P04_CrossThreadCompletion InFlight=1

Source: `results/interleaved/launch-1.csv`, 40 blocks.

| Arm | Time ratio | ns/op | B/op | Verdict |
| --- | --- | --- | --- | --- |
| Control | 1 | 300.4 | 0.0 |  |
| ControlAgain | 0.982 (0.898 to 1.146) | 295.3 | 0.0 |  |
| AsyncPromise | 0.977 (0.863 to 1.178) | 292.5 | 0.0 | no difference shown (-2.3%, ahead in 62% of blocks; needs 5.0%) |
| PlainTask | 1.570 (0.888 to 1.774) | 463.2 | 152.0 | no difference shown (+57.0%, ahead in 15% of blocks; needs 5.0%) |
| PromiseAsValueTask | 1.047 (0.983 to 1.192) | 316.0 | 0.0 | no difference shown (+4.7%, ahead in 15% of blocks; needs 5.0%) |

## P04_CrossThreadCompletion InFlight=1 (flowing-context process)

Source: `results/interleaved/launch-2-flowing.csv`, 40 blocks.

| Arm | Time ratio | ns/op | B/op | Verdict |
| --- | --- | --- | --- | --- |
| Control | 1 | 246.7 | 0.0 |  |
| PromiseFlowingContext | 1.013 (0.941 to 1.179) | 249.0 | 0.0 | no difference shown (+1.3%, ahead in 48% of blocks; needs 5.0%, no A/A arm) |

## P04_CrossThreadCompletion InFlight=1

Source: `results/interleaved/launch-2.csv`, 40 blocks.

| Arm | Time ratio | ns/op | B/op | Verdict |
| --- | --- | --- | --- | --- |
| Control | 1 | 290.4 | 0.0 |  |
| ControlAgain | 1.015 (0.935 to 1.115) | 294.7 | 0.0 |  |
| AsyncPromise | 1.003 (0.862 to 1.138) | 286.5 | 0.0 | no difference shown (+0.3%, ahead in 48% of blocks; needs 5.0%) |
| PlainTask | 1.685 (0.878 to 1.936) | 487.1 | 152.0 | no difference shown (+68.5%, ahead in 15% of blocks; needs 5.0%) |
| PromiseAsValueTask | 1.195 (1.092 to 1.371) | 339.3 | 0.0 | slower (19.5%, behind in 100% of blocks; needs 5.0%) |

## P04_CrossThreadCompletion InFlight=1 (flowing-context process)

Source: `results/interleaved/launch-3-flowing.csv`, 40 blocks.

| Arm | Time ratio | ns/op | B/op | Verdict |
| --- | --- | --- | --- | --- |
| Control | 1 | 280.8 | 0.0 |  |
| PromiseFlowingContext | 1.036 (0.894 to 1.153) | 293.4 | 0.0 | no difference shown (+3.6%, ahead in 40% of blocks; needs 5.0%, no A/A arm) |

## P04_CrossThreadCompletion InFlight=1

Source: `results/interleaved/launch-3.csv`, 40 blocks.

| Arm | Time ratio | ns/op | B/op | Verdict |
| --- | --- | --- | --- | --- |
| Control | 1 | 296.4 | 0.0 |  |
| ControlAgain | 1.017 (0.904 to 1.161) | 301.4 | 0.0 |  |
| AsyncPromise | 0.947 (0.912 to 1.123) | 279.4 | 0.0 | no difference shown (-5.3%, ahead in 68% of blocks; needs 5.0%) |
| PlainTask | 1.688 (0.974 to 1.934) | 496.5 | 152.0 | no difference shown (+68.8%, ahead in 15% of blocks; needs 5.0%) |
| PromiseAsValueTask | 1.084 (0.992 to 1.147) | 319.0 | 0.0 | no difference shown (+8.4%, ahead in 15% of blocks; needs 5.0%) |

## P04_CrossThreadCompletion InFlight=16 (flowing-context process)

Source: `results/interleaved/launch-1-flowing.csv`, 40 blocks.

| Arm | Time ratio | ns/op | B/op | Verdict |
| --- | --- | --- | --- | --- |
| Control | 1 | 82.5 | 133.0 |  |
| PromiseFlowingContext | 1.019 (0.995 to 1.039) | 83.5 | 0.0 | no difference shown (+1.9%, ahead in 18% of blocks; needs 5.0%, no A/A arm) |

## P04_CrossThreadCompletion InFlight=16

Source: `results/interleaved/launch-1.csv`, 40 blocks.

| Arm | Time ratio | ns/op | B/op | Verdict |
| --- | --- | --- | --- | --- |
| Control | 1 | 204.7 | 133.0 |  |
| ControlAgain | 0.976 (0.961 to 1.144) | 199.7 | 133.0 |  |
| AsyncPromise | 0.383 (0.375 to 0.441) | 78.2 | 0.0 | faster (61.7%, ahead in 100% of blocks; needs 5.0%) |
| PlainTask | 0.947 (0.924 to 1.704) | 193.8 | 152.0 | no difference shown (-5.3%, ahead in 72% of blocks; needs 5.0%) |
| PromiseAsValueTask | 0.462 (0.452 to 0.533) | 94.9 | 0.0 | faster (53.8%, ahead in 100% of blocks; needs 5.0%) |

## P04_CrossThreadCompletion InFlight=16 (flowing-context process)

Source: `results/interleaved/launch-2-flowing.csv`, 40 blocks.

| Arm | Time ratio | ns/op | B/op | Verdict |
| --- | --- | --- | --- | --- |
| Control | 1 | 81.3 | 133.0 |  |
| PromiseFlowingContext | 1.009 (0.960 to 1.026) | 81.7 | 0.0 | no difference shown (+0.9%, ahead in 35% of blocks; needs 5.0%, no A/A arm) |

## P04_CrossThreadCompletion InFlight=16

Source: `results/interleaved/launch-2.csv`, 40 blocks.

| Arm | Time ratio | ns/op | B/op | Verdict |
| --- | --- | --- | --- | --- |
| Control | 1 | 215.2 | 133.0 |  |
| ControlAgain | 0.990 (0.970 to 1.120) | 213.1 | 133.0 |  |
| AsyncPromise | 0.367 (0.359 to 0.429) | 79.4 | 0.0 | faster (63.3%, ahead in 100% of blocks; needs 5.0%) |
| PlainTask | 1.006 (0.985 to 1.343) | 216.9 | 152.0 | no difference shown (+0.6%, ahead in 38% of blocks; needs 5.0%) |
| PromiseAsValueTask | 0.435 (0.421 to 0.511) | 93.7 | 0.0 | faster (56.5%, ahead in 100% of blocks; needs 5.0%) |

## P04_CrossThreadCompletion InFlight=16 (flowing-context process)

Source: `results/interleaved/launch-3-flowing.csv`, 40 blocks.

| Arm | Time ratio | ns/op | B/op | Verdict |
| --- | --- | --- | --- | --- |
| Control | 1 | 80.4 | 133.0 |  |
| PromiseFlowingContext | 1.006 (0.902 to 1.030) | 81.2 | 0.0 | no difference shown (+0.6%, ahead in 32% of blocks; needs 5.0%, no A/A arm) |

## P04_CrossThreadCompletion InFlight=16

Source: `results/interleaved/launch-3.csv`, 40 blocks.

| Arm | Time ratio | ns/op | B/op | Verdict |
| --- | --- | --- | --- | --- |
| Control | 1 | 210.1 | 133.0 |  |
| ControlAgain | 1.024 (0.871 to 1.043) | 215.6 | 133.0 |  |
| AsyncPromise | 0.380 (0.373 to 0.389) | 79.7 | 0.0 | faster (62.0%, ahead in 100% of blocks; needs 5.0%) |
| PlainTask | 0.976 (0.957 to 1.560) | 205.2 | 152.0 | no difference shown (-2.4%, ahead in 75% of blocks; needs 5.0%) |
| PromiseAsValueTask | 0.444 (0.437 to 0.452) | 93.3 | 0.0 | faster (55.6%, ahead in 98% of blocks; needs 5.0%) |

## P05_InboxDelivery Deliveries=1 (flowing-context process)

Source: `results/interleaved/launch-1-flowing.csv`, 40 blocks.

| Arm | Time ratio | ns/op | B/op | Verdict |
| --- | --- | --- | --- | --- |
| Control | 1 | 153.8 | 144.0 |  |
| PromiseFlowingContext | 1.200 (1.192 to 1.206) | 184.5 | 144.0 | slower (20.0%, behind in 100% of blocks; needs 5.0%, no A/A arm) |

## P05_InboxDelivery Deliveries=1

Source: `results/interleaved/launch-1.csv`, 40 blocks.

| Arm | Time ratio | ns/op | B/op | Verdict |
| --- | --- | --- | --- | --- |
| Control | 1 | 253.1 | 144.0 |  |
| ControlAgain | 1.128 (0.940 to 1.150) | 285.2 | 144.0 |  |
| PromiseAsValueTask | 1.278 (0.611 to 1.294) | 323.2 | 144.0 | no difference shown (+27.8%, ahead in 22% of blocks; needs 25.7%) |

## P05_InboxDelivery Deliveries=1 (flowing-context process)

Source: `results/interleaved/launch-2-flowing.csv`, 40 blocks.

| Arm | Time ratio | ns/op | B/op | Verdict |
| --- | --- | --- | --- | --- |
| Control | 1 | 162.8 | 144.0 |  |
| PromiseFlowingContext | 1.123 (1.091 to 1.138) | 183.1 | 144.0 | slower (12.3%, behind in 100% of blocks; needs 5.0%, no A/A arm) |

## P05_InboxDelivery Deliveries=1

Source: `results/interleaved/launch-2.csv`, 40 blocks.

| Arm | Time ratio | ns/op | B/op | Verdict |
| --- | --- | --- | --- | --- |
| Control | 1 | 257.7 | 144.0 |  |
| ControlAgain | 1.102 (0.906 to 1.120) | 286.1 | 144.0 |  |
| PromiseAsValueTask | 1.252 (0.813 to 1.266) | 322.6 | 144.0 | no difference shown (+25.2%, ahead in 22% of blocks; needs 20.4%) |

## P05_InboxDelivery Deliveries=1 (flowing-context process)

Source: `results/interleaved/launch-3-flowing.csv`, 40 blocks.

| Arm | Time ratio | ns/op | B/op | Verdict |
| --- | --- | --- | --- | --- |
| Control | 1 | 158.1 | 144.0 |  |
| PromiseFlowingContext | 1.157 (1.141 to 1.166) | 182.7 | 144.0 | slower (15.7%, behind in 100% of blocks; needs 5.0%, no A/A arm) |

## P05_InboxDelivery Deliveries=1

Source: `results/interleaved/launch-3.csv`, 40 blocks.

| Arm | Time ratio | ns/op | B/op | Verdict |
| --- | --- | --- | --- | --- |
| Control | 1 | 271.9 | 144.0 |  |
| ControlAgain | 1.092 (0.561 to 1.106) | 296.8 | 144.0 |  |
| PromiseAsValueTask | 1.228 (0.796 to 1.236) | 332.1 | 144.0 | no difference shown (+22.8%, ahead in 28% of blocks; needs 18.4%) |

## P05_InboxDelivery Deliveries=16 (flowing-context process)

Source: `results/interleaved/launch-1-flowing.csv`, 40 blocks.

| Arm | Time ratio | ns/op | B/op | Verdict |
| --- | --- | --- | --- | --- |
| Control | 1 | 159.5 | 410.0 |  |
| PromiseFlowingContext | 1.142 (1.124 to 1.146) | 181.9 | 144.0 | slower (14.2%, behind in 100% of blocks; needs 5.0%, no A/A arm) |

## P05_InboxDelivery Deliveries=16

Source: `results/interleaved/launch-1.csv`, 40 blocks.

| Arm | Time ratio | ns/op | B/op | Verdict |
| --- | --- | --- | --- | --- |
| Control | 1 | 495.3 | 410.0 |  |
| ControlAgain | 1.200 (0.667 to 1.363) | 572.6 | 410.0 |  |
| PromiseAsValueTask | 0.649 (0.328 to 0.755) | 316.2 | 144.0 | no difference shown (-35.1%, ahead in 100% of blocks; needs 40.0%) |

## P05_InboxDelivery Deliveries=16 (flowing-context process)

Source: `results/interleaved/launch-2-flowing.csv`, 40 blocks.

| Arm | Time ratio | ns/op | B/op | Verdict |
| --- | --- | --- | --- | --- |
| Control | 1 | 164.7 | 410.0 |  |
| PromiseFlowingContext | 1.101 (1.087 to 1.136) | 180.9 | 144.0 | slower (10.1%, behind in 100% of blocks; needs 5.0%, no A/A arm) |

## P05_InboxDelivery Deliveries=16

Source: `results/interleaved/launch-2.csv`, 40 blocks.

| Arm | Time ratio | ns/op | B/op | Verdict |
| --- | --- | --- | --- | --- |
| Control | 1 | 620.6 | 410.0 |  |
| ControlAgain | 0.741 (0.720 to 1.529) | 468.5 | 410.0 |  |
| PromiseAsValueTask | 0.551 (0.531 to 0.868) | 338.3 | 144.0 | no difference shown (-44.9%, ahead in 100% of blocks; needs 51.9%) |

## P05_InboxDelivery Deliveries=16 (flowing-context process)

Source: `results/interleaved/launch-3-flowing.csv`, 40 blocks.

| Arm | Time ratio | ns/op | B/op | Verdict |
| --- | --- | --- | --- | --- |
| Control | 1 | 165.8 | 410.0 |  |
| PromiseFlowingContext | 1.087 (1.077 to 1.099) | 180.4 | 144.0 | slower (8.7%, behind in 100% of blocks; needs 5.0%, no A/A arm) |

## P05_InboxDelivery Deliveries=16

Source: `results/interleaved/launch-3.csv`, 40 blocks.

| Arm | Time ratio | ns/op | B/op | Verdict |
| --- | --- | --- | --- | --- |
| Control | 1 | 539.1 | 410.0 |  |
| ControlAgain | 1.169 (0.651 to 1.371) | 619.0 | 410.0 |  |
| PromiseAsValueTask | 0.546 (0.509 to 0.706) | 322.8 | 144.0 | faster (45.4%, ahead in 100% of blocks; needs 33.8%) |

## P06_SendLock Waiters=0

Source: `results/interleaved/launch-1.csv`, 40 blocks.

| Arm | Time ratio | ns/op | B/op | Verdict |
| --- | --- | --- | --- | --- |
| Control | 1 | 26.8 | 1.1 |  |
| ControlAgain | 1.014 (0.897 to 1.019) | 27.1 | 1.1 |  |
| ProtoPromiseAsyncLock | 0.542 (0.478 to 0.620) | 14.5 | 1.1 | faster (45.8%, ahead in 100% of blocks; needs 5.0%) |
| Semaphore | 0.649 (0.583 to 0.727) | 17.4 | 1.1 | faster (35.1%, ahead in 98% of blocks; needs 5.0%) |

## P06_SendLock Waiters=0

Source: `results/interleaved/launch-2.csv`, 40 blocks.

| Arm | Time ratio | ns/op | B/op | Verdict |
| --- | --- | --- | --- | --- |
| Control | 1 | 26.6 | 1.1 |  |
| ControlAgain | 1.005 (0.869 to 1.042) | 26.8 | 1.1 |  |
| ProtoPromiseAsyncLock | 0.531 (0.458 to 0.622) | 14.1 | 1.1 | faster (46.9%, ahead in 100% of blocks; needs 5.0%) |
| Semaphore | 0.657 (0.571 to 0.755) | 17.5 | 1.1 | faster (34.3%, ahead in 100% of blocks; needs 5.0%) |

## P06_SendLock Waiters=0

Source: `results/interleaved/launch-3.csv`, 40 blocks.

| Arm | Time ratio | ns/op | B/op | Verdict |
| --- | --- | --- | --- | --- |
| Control | 1 | 26.6 | 1.1 |  |
| ControlAgain | 1.000 (0.993 to 1.072) | 26.6 | 1.1 |  |
| ProtoPromiseAsyncLock | 0.525 (0.521 to 0.612) | 14.0 | 1.1 | faster (47.5%, ahead in 100% of blocks; needs 5.0%) |
| Semaphore | 0.647 (0.638 to 0.740) | 17.2 | 1.1 | faster (35.3%, ahead in 100% of blocks; needs 5.0%) |

## P06_SendLock Waiters=15

Source: `results/interleaved/launch-1.csv`, 40 blocks.

| Arm | Time ratio | ns/op | B/op | Verdict |
| --- | --- | --- | --- | --- |
| Control | 1 | 1,137.4 | 1.1 |  |
| ControlAgain | 1.020 (1.006 to 1.027) | 1,159.3 | 1.1 |  |
| ProtoPromiseAsyncLock | 0.559 (0.556 to 0.578) | 634.9 | 1.1 | faster (44.1%, ahead in 100% of blocks; needs 5.0%) |
| Semaphore | 0.747 (0.725 to 0.799) | 847.6 | 1,321.1 | faster (25.3%, ahead in 100% of blocks; needs 5.0%) |

## P06_SendLock Waiters=15

Source: `results/interleaved/launch-2.csv`, 40 blocks.

| Arm | Time ratio | ns/op | B/op | Verdict |
| --- | --- | --- | --- | --- |
| Control | 1 | 1,168.8 | 1.1 |  |
| ControlAgain | 0.970 (0.963 to 0.991) | 1,133.4 | 1.1 |  |
| ProtoPromiseAsyncLock | 0.550 (0.546 to 0.565) | 641.5 | 1.1 | faster (45.0%, ahead in 100% of blocks; needs 5.9%) |
| Semaphore | 0.866 (0.665 to 0.930) | 1,007.7 | 1,321.1 | faster (13.4%, ahead in 98% of blocks; needs 5.9%) |

## P06_SendLock Waiters=15

Source: `results/interleaved/launch-3.csv`, 40 blocks.

| Arm | Time ratio | ns/op | B/op | Verdict |
| --- | --- | --- | --- | --- |
| Control | 1 | 1,132.1 | 1.1 |  |
| ControlAgain | 1.001 (0.994 to 1.020) | 1,137.7 | 1.1 |  |
| ProtoPromiseAsyncLock | 0.552 (0.542 to 0.570) | 625.4 | 1.1 | faster (44.8%, ahead in 100% of blocks; needs 5.0%) |
| Semaphore | 0.907 (0.683 to 0.967) | 1,025.3 | 1,321.1 | faster (9.3%, ahead in 95% of blocks; needs 5.0%) |

