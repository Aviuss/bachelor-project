import json
import math
import os
import pickle

from Chamaeleo.methods import ecc, fixed, flowed
from Chamaeleo.utils.pipelines import TranscodePipeline

SCHEMES = {
    "Church": fixed.Church,
    "Goldman": fixed.Goldman,
    "Grass": fixed.Grass,
    "Blawat": fixed.Blawat,
    "DNAFountain": flowed.DNAFountain,
    "YinYangCode": flowed.YinYangCode,
}

ERROR_CORRECTIONS = {
    "Hamming": ecc.Hamming,
    "ReedSolomon": ecc.ReedSolomon,
}


def encode(config, input_dir, output_dir):
    name = os.path.splitext(config["input_file"])[0]
    coding_scheme = SCHEMES[config["scheme"]](**config["params"])
    error_correction = None
    if config["error_correction"] is not None:
        ec_config = config["error_correction"]
        error_correction = ERROR_CORRECTIONS[ec_config["name"]](**ec_config["params"])
    input_path = os.path.join(input_dir, config["input_file"])
    segments = math.ceil(os.path.getsize(input_path) * 8 / config["segment_length"])
    if segments > 2 ** config["index_length"]:
        raise ValueError("index_length {} is too small for {} segments".format(config["index_length"], segments))

    pipeline = TranscodePipeline(coding_scheme=coding_scheme, error_correction=error_correction, need_logs=True)
    result = pipeline.transcode(direction="t_c", input_path=input_path, segment_length=config["segment_length"],
                                index=True, index_length=config["index_length"])

    with open(os.path.join(output_dir, name + ".fasta"), "w") as f:
        for i, sequence in enumerate(result["dna"]):
            f.write(">seq_{}\n{}\n".format(i, "".join(sequence)))

    with open(os.path.join(output_dir, name + ".pkl"), "wb") as f:
        pickle.dump({"coding_scheme": coding_scheme, "error_correction": error_correction,
                     "index_length": config["index_length"]}, f)

    return pipeline


def decode(config, input_dir, output_dir):
    with open(os.path.join(input_dir, config["model_file"]), "rb") as f:
        model = pickle.load(f)

    sequences = []
    with open(os.path.join(input_dir, config["input_file"])) as f:
        for line in f:
            line = line.strip()
            if line.startswith(">"):
                sequences.append("")
            elif line:
                sequences[-1] += line

    pipeline = TranscodePipeline(coding_scheme=model["coding_scheme"], error_correction=model["error_correction"],
                                 need_logs=True)
    pipeline.transcode(direction="t_s", input_string=[list(s) for s in sequences],
                       output_path=os.path.join(output_dir, config["output_file"]), index=True,
                       index_length=model["index_length"])

    return pipeline


MODES = {"encode": encode, "decode": decode}


def main():
    input_dir = os.environ["INPUT_DIR"]
    output_dir = os.environ["OUTPUT_DIR"]

    with open(os.path.join(input_dir, "config.json")) as f:
        config = json.load(f)

    os.makedirs(output_dir, exist_ok=True)
    pipeline = MODES[config["mode"]](config, input_dir, output_dir)
    pipeline.output_records(type="string")


if __name__ == "__main__":
    main()
