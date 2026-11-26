using System;
using Shared.Contracts;

namespace Agent.Runner.Docker.Implementations;

public class DT4DDS : DockerRunner
{
    public DT4DDS(Assignment assignment) : base(assignment, "dt4dds-custom:v1")
    {
        ContainerInputDir = "/data/input";
        ContainerOutputDir = "/data/output";
    }

}
